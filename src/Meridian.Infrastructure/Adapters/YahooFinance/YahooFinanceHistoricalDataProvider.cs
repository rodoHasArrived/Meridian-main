using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Core.Diagnostics;
using Meridian.Core.Exceptions;
using Meridian.Contracts.Domain.Models;
using Meridian.Domain.Models;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Contracts;
using Meridian.Infrastructure.DataSources;
using Meridian.Infrastructure.Http;
using Meridian.Infrastructure.Resilience;
using Meridian.Infrastructure.Utilities;
using Serilog;
using DomainAggregateTimeframe = Meridian.Domain.Models.AggregateTimeframe;

namespace Meridian.Infrastructure.Adapters.YahooFinance;

/// <summary>
/// Retrieves historical OHLCV data from the Yahoo Finance chart API.
/// </summary>
[DataSource("yahoo", "Yahoo Finance (free)", DataSourceType.Historical, DataSourceCategory.Free,
    Priority = 22, Description = "Free daily and intraday OHLCV via Yahoo Finance unofficial API")]
[ImplementsAdr("ADR-001", "Yahoo Finance historical data provider implementation")]
[ImplementsAdr("ADR-004", "All async methods support CancellationToken")]
[ImplementsAdr("ADR-005", "Attribute-based provider discovery")]
public sealed class YahooFinanceHistoricalDataProvider : BaseHistoricalDataProvider, IHistoricalAggregateBarProvider
{
    internal TimeProvider Clock { get; init; } = TimeProvider.System;

    private const string ApiBaseUrl = "https://query1.finance.yahoo.com/v8/finance/chart";

    private static readonly IReadOnlyList<DataGranularity> IntradayGranularities =
    [
        DataGranularity.Minute1,
        DataGranularity.Minute5,
        DataGranularity.Minute15,
        DataGranularity.Minute30,
        DataGranularity.Hour1,
        DataGranularity.Hour4
    ];

    public override string Name => "yahoo";
    public override string DisplayName => "Yahoo Finance (free)";
    public override string Description => "Free daily and intraday OHLCV with adjusted prices for global equities, ETFs, and indices.";
    protected override string HttpClientName => HttpClientNames.YahooFinanceHistorical;
    public override int Priority => RuntimeOptions?.Priority ?? Meridian.Core.Config.BackfillProviderCatalog.YahooPriority;
    public override TimeSpan RateLimitDelay => RuntimeOptions?.Requests is { } requests
        ? TimeSpan.FromTicks((RuntimeOptions.Window ?? RateLimitWindow).Ticks / requests)
        : TimeSpan.FromSeconds(0.5);
    public override int MaxRequestsPerWindow => RuntimeOptions?.Requests ?? Meridian.Core.Config.BackfillProviderCatalog.YahooPerHour;
    public override TimeSpan RateLimitWindow => RuntimeOptions?.Window ?? TimeSpan.FromHours(1);
    protected override bool HasKnownQuota => false; // The adapter's safety limit is not a published Yahoo quota.

    public override HistoricalDataCapabilities Capabilities { get; } =
        HistoricalDataCapabilities.BarsOnly with
        {
            Intraday = true,
            SupportedMarkets = ["US", "UK", "DE", "JP", "CA", "AU", "HK", "SG"]
        };

    public IReadOnlyList<DataGranularity> SupportedGranularities => IntradayGranularities;

    /// <inheritdoc />
    public bool UsesRegularSessionIntervals(DataGranularity granularity)
        => granularity != DataGranularity.Hour4 && SupportedGranularities.Contains(granularity);

    public YahooFinanceHistoricalDataProvider(HttpClient? httpClient = null, ILogger? log = null, BackfillProviderRuntimeOptions? runtimeOptions = null)
        : base(httpClient, log, runtimeOptions: runtimeOptions)
    {
        if (!Http.DefaultRequestHeaders.Contains("User-Agent"))
            Http.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");
    }

    protected override string NormalizeSymbol(string symbol) => SymbolNormalization.NormalizeForYahoo(symbol);

    public override async Task<bool> IsAvailableAsync(CancellationToken ct = default)
    {
        try
        {
            using var response = await ExecuteGetAsync($"{ApiBaseUrl}/AAPL?range=1d&interval=1d", "AAPL", "availability", ct).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // A cancelled probe says nothing about availability; let the caller stop.
            throw;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Daily bars prefer the adjusted-close set (fully adjusted); rows without it fall back to split-adjusted prices and are refused by consumers that require fully adjusted bars.</summary>
    public override HistoricalPriceBasis DeclaredDailyPriceBasis => HistoricalPriceBasis.FullyAdjusted;

    public override async Task<IReadOnlyList<HistoricalBar>> GetDailyBarsAsync(
        string symbol,
        DateOnly? from,
        DateOnly? to,
        CancellationToken ct = default)
    {
        var adjustedBars = await GetAdjustedDailyBarsAsync(symbol, from, to, ct).ConfigureAwait(false);
        return adjustedBars.Select(b => b.ToHistoricalBar(preferAdjusted: true)).ToList();
    }

    public override async Task<IReadOnlyList<AdjustedHistoricalBar>> GetAdjustedDailyBarsAsync(
        string symbol,
        DateOnly? from,
        DateOnly? to,
        CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ValidateSymbol(symbol);

        var normalizedSymbol = NormalizeSymbol(symbol);
        var url = BuildRequestUrl(normalizedSymbol, from, to, "1d", includePrePost: false, includeEvents: true);

        var requestedAt = Clock.GetUtcNow();
        using var response = await ExecuteGetAsync(url, symbol, "daily bars", ct).ConfigureAwait(false);
        var httpResult = await HandleHttpResponseAsync(response, symbol, "daily bars", ct).ConfigureAwait(false);
        if (httpResult.IsNotFound)
            return Array.Empty<AdjustedHistoricalBar>();
        if (httpResult.IsRateLimited)
            throw CreateRateLimitException($"Yahoo Finance rate limit exceeded for {symbol}", symbol,
                httpResult.RetryAfter ?? TimeSpan.FromSeconds(60), response);
        if (httpResult.IsAuthError)
            throw new ConnectionException("Yahoo Finance refused authentication.", provider: Name);
        if (!httpResult.IsSuccess)
            throw new DataProviderException("Yahoo Finance daily bars request failed.", provider: Name, symbol: symbol);
        if (CorporateActionFetchResult.IsPartialResponse(response) || response.StatusCode == HttpStatusCode.Accepted)
            throw new DataProviderException("Yahoo Finance returned incomplete daily bars.", provider: Name, symbol: symbol);

        var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        YahooChart? chart;
        try
        {
            chart = DeserializeResponse<YahooChartResponse>(json, symbol)?.Chart;
        }
        catch (DataProviderException ex)
        {
            throw new InvalidOperationException($"Failed to parse Yahoo Finance data for {symbol}: {ex.Message}", ex);
        }
        if (chart is null || chart.Error.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null) || chart.Result is null)
            throw new DataProviderException("Yahoo Finance did not return a successful daily chart.", provider: Name, symbol: symbol);
        if (chart.Result.Count == 0)
            return Array.Empty<AdjustedHistoricalBar>();

        var result = chart.Result.Count == 1 ? chart.Result[0] : null;
        if (result?.Meta?.Symbol is { } actual && !MatchesDailySymbol(normalizedSymbol, actual))
            throw new DataProviderException($"Unexpected Yahoo daily identity for {symbol}.", provider: Name, symbol: symbol);
        var timestamps = result?.Timestamp;
        var quote = result?.Indicators?.Quote is { Count: 1 } quotes ? quotes[0] : null;
        // Yahoo represents an unknown symbol with metadata, null timestamps and an empty quote.
        if (timestamps is null && result is { HasTimestampField: true, Meta: not null, Events: null, Indicators.AdjClose: null }
            && quote is { Open: null, High: null, Low: null, Close: null, Volume: null })
            return Array.Empty<AdjustedHistoricalBar>();

        if (timestamps is null || quote is null ||
            quote.Open?.Length != timestamps.Length || quote.High?.Length != timestamps.Length ||
            quote.Low?.Length != timestamps.Length || quote.Close?.Length != timestamps.Length ||
            (quote.Volume is not null && quote.Volume.Length != timestamps.Length))
            throw new DataProviderException("Yahoo Finance daily chart is missing aligned quote data.", provider: Name, symbol: symbol);

        // Preserve the established adapter exception for invalid corporate-action evidence.
        try
        {
            var bars = ParseChartResult(result!, symbol, from, to, requestedAt, ct).OrderBy(bar => bar.SessionDate).ToList();
            ct.ThrowIfCancellationRequested();
            return bars;
        }
        catch (DataProviderException ex)
        {
            throw new InvalidOperationException($"Failed to parse Yahoo Finance data for {symbol}: {ex.Message}", ex);
        }
    }

    private static bool MatchesDailySymbol(string requested, string reported)
    {
        if (reported.Equals(requested, StringComparison.OrdinalIgnoreCase))
            return true;

        // Yahoo can return the canonical preferred symbol for a request
        // in Nasdaq Integrated notation. Only convert the explicitly
        // identified preferred series, never a bare class-share response.
        return PreferredSeriesSymbol.TryParse(reported, PreferredSymbolConvention.Canonical, out var preferred) &&
            preferred.Format(PreferredSymbolConvention.NasdaqIntegrated).Equals(requested, StringComparison.OrdinalIgnoreCase);
    }

    public async Task<IReadOnlyList<AggregateBar>> GetAggregateBarsAsync(
        string symbol,
        DataGranularity granularity,
        DateOnly? from,
        DateOnly? to,
        CancellationToken ct = default)
    {
        ThrowIfDisposed();
        ValidateSymbol(symbol);

        if (!SupportedGranularities.Contains(granularity))
        {
            throw new InvalidOperationException(
                $"Yahoo Finance does not support {granularity.ToDisplayName()} intraday backfill.");
        }

        var normalizedSymbol = NormalizeSymbol(symbol);
        ct.ThrowIfCancellationRequested();
        return await FetchIntradayBarsAsync(symbol, normalizedSymbol, granularity, from, to, ct).ConfigureAwait(false);
    }

    private static string BuildRequestUrl(string normalizedSymbol, DateOnly? from, DateOnly? to, string interval, bool includePrePost, bool includeEvents)
    {
        var period1 = from.HasValue
            ? new DateTimeOffset(from.Value.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero).ToUnixTimeSeconds()
            : new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
        var period2 = to.HasValue
            ? new DateTimeOffset(to.Value.ToDateTime(TimeOnly.MaxValue), TimeSpan.Zero).ToUnixTimeSeconds()
            : DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        // Exchange metadata arrives with the response. Fetch a UTC day on either
        // side of daily and hourly date bounds so positive-offset sessions (such as Sydney)
        // are not excluded before we can filter by their exchange-local date.
        if (interval is "1d" or "60m")
        {
            if (from.HasValue && from.Value > DateOnly.MinValue)
                period1 -= (long)TimeSpan.FromDays(1).TotalSeconds;
            if (to.HasValue && to.Value < DateOnly.MaxValue)
                period2 += (long)TimeSpan.FromDays(1).TotalSeconds + 1;
        }
        var url =
            $"{ApiBaseUrl}/{Uri.EscapeDataString(normalizedSymbol)}?period1={period1}&period2={period2}&interval={interval}&includePrePost={includePrePost.ToString().ToLowerInvariant()}";
        return includeEvents ? $"{url}&events=div,splits" : url;
    }

    private List<AdjustedHistoricalBar> ParseChartResult(YahooChartResult chartResult, string symbol,
        DateOnly? from, DateOnly? to, DateTimeOffset requestedAt, CancellationToken ct)
    {
        // Without an exchange clock, the UTC label can still be today's session
        // west of Greenwich. Only close it once that date has ended everywhere.
        var exchangeToday = GetExchangeLocalDate(requestedAt, chartResult.Meta, fallbackOffsetSeconds: -12 * 3600);
        var timestamps = chartResult.Timestamp ?? Array.Empty<long>();
        if (chartResult.Indicators?.Quote is not { Count: > 0 })
            throw new DataProviderException("Yahoo Finance response missing indicator data");

        var quote = chartResult.Indicators.Quote[0];
        var adjClose = chartResult.Indicators.AdjClose?.FirstOrDefault()?.AdjClose;
        var dividendsBySession = IndexEvents(
            chartResult.Events?.Dividends,
            static dividend => dividend.Date,
            static dividend => ProviderCorporateActionObservation.ClassifyCashDividend(dividend.Amount),
            chartResult.Meta,
            "dividend");
        var splitsBySession = IndexEvents(
            chartResult.Events?.Splits,
            static split => split.Date,
            static split => ProviderCorporateActionObservation.ClassifySplitRatio(split.Numerator, split.Denominator),
            chartResult.Meta,
            "split");
        var bars = new List<AdjustedHistoricalBar>();
        var hasRequestedQuote = false;

        for (var i = 0; i < timestamps.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            var sessionDate = GetExchangeLocalDate(DateTimeOffset.FromUnixTimeSeconds(timestamps[i]), chartResult.Meta);
            if (from.HasValue && sessionDate < from.Value)
                continue;
            if (to.HasValue && sessionDate > to.Value)
                continue;

            hasRequestedQuote = true;
            var open = GetDecimalValue(quote.Open, i);
            var high = GetDecimalValue(quote.High, i);
            var low = GetDecimalValue(quote.Low, i);
            var close = GetDecimalValue(quote.Close, i);
            var volume = ReadVolume(quote.Volume, i, timestamps[i]);
            if (open is null || high is null || low is null || close is null || !IsValidOhlc(open.Value, high.Value, low.Value, close.Value))
                continue;

            var adjCloseValue = adjClose is not null && i < adjClose.Length ? GetDecimalValue(adjClose, i) : null;
            // Split evidence comes only from Yahoo's declared split events. The adjclose/close
            // ratio also moves on dividends, so it is never used to infer a split.
            var splitFactor = splitsBySession.TryGetValue(sessionDate, out var split) ? split.Value : null;
            var dividendAmount = dividendsBySession.TryGetValue(sessionDate, out var dividend) ? dividend.Value : null;

            bars.Add(new AdjustedHistoricalBar(
                Symbol: symbol.ToUpperInvariant(),
                SessionDate: sessionDate,
                Open: open.Value,
                High: high.Value,
                Low: low.Value,
                Close: close.Value,
                Volume: decimal.ToInt64(volume ?? 0),
                Source: Name,
                SequenceNumber: sessionDate.DayNumber,
                AdjustedOpen: adjCloseValue.HasValue ? open.Value * (adjCloseValue.Value / close.Value) : null,
                AdjustedHigh: adjCloseValue.HasValue ? high.Value * (adjCloseValue.Value / close.Value) : null,
                AdjustedLow: adjCloseValue.HasValue ? low.Value * (adjCloseValue.Value / close.Value) : null,
                AdjustedClose: adjCloseValue,
                AdjustedVolume: null,
                SplitFactor: splitFactor,
                DividendAmount: dividendAmount,
                // Yahoo's ordinary historical OHLC already incorporates stock splits.
                PriceBasis: HistoricalPriceBasis.SplitAdjusted,
                AdjustedPriceBasis: HistoricalPriceBasis.FullyAdjusted)
            {
                AggregateWindow = new(DateTimeOffset.FromUnixTimeSeconds(timestamps[i]), "1d", TimeSpan.FromDays(1), "daily", false)
                { IsPartial = sessionDate >= exchangeToday },
                ExactVolume = volume % 1m != 0m ? volume : null,
                VolumeStatus = volume.HasValue ? VolumeAvailability.Available : VolumeAvailability.Unavailable
            });
        }

        if (hasRequestedQuote && bars.Count == 0)
            throw new DataProviderException("Yahoo Finance provided no usable quotes for its reported daily timestamps.", provider: Name, symbol: symbol);

        return bars;
    }

    /// <summary>
    /// Associates Yahoo corporate-action events with the exchange-local session of their own
    /// event timestamp, rather than requiring the event key to equal a bar timestamp. Invalid
    /// events and disagreeing events on one session reject the response; identical duplicates
    /// collapse, and neutral events (a 1:1 split, a zero dividend) declare nothing.
    /// </summary>
    private static Dictionary<DateOnly, CorporateActionObservation> IndexEvents<TEvent>(
        Dictionary<string, TEvent>? events,
        Func<TEvent, long?> eventTimestamp,
        Func<TEvent, CorporateActionObservation> classify,
        YahooMeta? meta,
        string eventKind)
        where TEvent : class
    {
        var bySession = new Dictionary<DateOnly, CorporateActionObservation>();
        if (events is null)
            return bySession;

        foreach (var (key, item) in events)
        {
            if (item is null)
                throw new DataProviderException($"Yahoo Finance {eventKind} event {key} is empty");

            long? timestamp = eventTimestamp(item);
            if (timestamp is null && long.TryParse(key, NumberStyles.Integer, CultureInfo.InvariantCulture, out var keyTimestamp))
                timestamp = keyTimestamp;
            if (timestamp is null)
                throw new DataProviderException($"Yahoo Finance {eventKind} event has no usable timestamp");

            var observation = classify(item);
            if (observation.State is CorporateActionObservationState.Missing or CorporateActionObservationState.Invalid)
                throw new DataProviderException($"Yahoo Finance {eventKind} event has an invalid value");

            var sessionDate = GetExchangeLocalDate(DateTimeOffset.FromUnixTimeSeconds(timestamp.Value), meta);
            if (bySession.TryGetValue(sessionDate, out var existing))
            {
                if (existing != observation)
                    throw new DataProviderException(
                        $"Yahoo Finance returned conflicting {eventKind} events for session {sessionDate:yyyy-MM-dd}");
                continue;
            }

            bySession[sessionDate] = observation;
        }

        return bySession;
    }

    private async Task<IReadOnlyList<AggregateBar>> FetchIntradayBarsAsync(
        string symbol,
        string normalizedSymbol,
        DataGranularity granularity,
        DateOnly? from,
        DateOnly? to,
        CancellationToken ct)
    {
        var spec = GetIntradaySpec(granularity);
        var effectiveFrom = from ?? new DateOnly(2000, 1, 1);
        var effectiveTo = to ?? DateOnly.FromDateTime(Clock.GetUtcNow().UtcDateTime);

        if (effectiveTo < effectiveFrom)
            return Array.Empty<AggregateBar>();

        var bars = new List<AggregateBar>();
        var chunkStart = effectiveFrom;

        while (chunkStart <= effectiveTo)
        {
            // Leave room for both UTC guard days within the hourly request cap.
            var days = spec.MaxDaysPerRequest - (spec.Interval == "60m" ? 2 : 0);
            var chunkEnd = chunkStart.AddDays(Math.Min(days - 1, effectiveTo.DayNumber - chunkStart.DayNumber));

            var chunkBars = await FetchIntradayChunkAsync(symbol, normalizedSymbol, granularity, spec, chunkStart, chunkEnd, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (granularity == DataGranularity.Hour4 && chunkBars.Count == 0 &&
                (chunkStart != effectiveFrom || chunkEnd != effectiveTo))
                throw new DataProviderException($"No Yahoo coverage for chunk [{chunkStart}..{chunkEnd}].", provider: Name, symbol: symbol);
            bars.AddRange(chunkBars);
            if (chunkEnd == effectiveTo)
                break;
            chunkStart = chunkEnd.AddDays(1);
        }

        ct.ThrowIfCancellationRequested();
        return bars;
    }

    private async Task<IReadOnlyList<AggregateBar>> FetchIntradayChunkAsync(
        string symbol,
        string normalizedSymbol,
        DataGranularity granularity,
        YahooIntervalSpec spec,
        DateOnly from,
        DateOnly to,
        CancellationToken ct)
    {
        var url = BuildRequestUrl(normalizedSymbol, from, to, spec.Interval, includePrePost: false, includeEvents: false);
        using var response = await ExecuteGetAsync(url, symbol, $"{granularity.ToDisplayName()} intraday bars", ct).ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            var errorContent = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var vendorMessage = RuntimeDiagnosticRedactor.SanitizeText(
                TryExtractYahooErrorDescription(errorContent, out var description)
                    ? description
                    : response.ReasonPhrase ?? "Unprocessable Entity");

            Log.Warning(
                "Yahoo Finance rejected {Granularity} intraday chunk for {Symbol} [{From}..{To}]: {Message}",
                granularity.ToDisplayName(),
                symbol,
                from,
                to,
                vendorMessage);

            throw new InvalidOperationException(
                $"Yahoo Finance rejected {granularity.ToDisplayName()} intraday request for {symbol} [{from}..{to}]: {vendorMessage}");
        }

        var httpResult = await HandleHttpResponseAsync(response, symbol, $"{granularity.ToDisplayName()} intraday bars", ct).ConfigureAwait(false);
        if (httpResult.IsNotFound)
            return Array.Empty<AggregateBar>();
        if (httpResult.IsRateLimited)
            throw CreateRateLimitException($"Yahoo Finance rate limit exceeded for {symbol}", symbol,
                httpResult.RetryAfter ?? TimeSpan.FromSeconds(60), response);
        if (!httpResult.IsSuccess)
            throw new InvalidOperationException($"Failed to fetch Yahoo Finance data for {symbol}: {httpResult.ErrorMessage ?? "HTTP error"}");

        if (CorporateActionFetchResult.IsPartialResponse(response) || response.StatusCode == HttpStatusCode.Accepted)
            throw new DataProviderException("Yahoo Finance returned incomplete intraday data.", provider: Name, symbol: symbol);

        var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            var chart = DeserializeResponse<YahooChartResponse>(json, symbol)?.Chart;
            if (chart?.Result is null || chart.Error.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
            {
                var reason = TryExtractYahooErrorDescription(json, out var message)
                    ? RuntimeDiagnosticRedactor.SanitizeText(message) : "missing chart result";
                throw new DataProviderException($"Yahoo intraday error [{from}..{to}]: {reason}");
            }
            if (chart.Result.Count == 0)
                return Array.Empty<AggregateBar>();
            if (chart.Result.Count != 1 || chart.Result[0] is not { } result ||
                (result.Meta?.Symbol is { } actual && !string.Equals(actual, normalizedSymbol, StringComparison.OrdinalIgnoreCase)))
                throw new DataProviderException($"Unexpected Yahoo intraday identity for {symbol}.");

            if (spec.Interval == "60m" && result.Meta?.DataGranularity is { } cadence && cadence is not ("60m" or "1h"))
                throw new DataProviderException($"Unexpected Yahoo interval {cadence} for hourly data.");
            return ParseAggregateChartResult(result, symbol, granularity, from, to, ct);
        }
        catch (DataProviderException ex)
        {
            throw new InvalidOperationException(
                $"Failed to parse Yahoo Finance {granularity.ToDisplayName()} intraday data for {symbol}: {ex.Message}",
                ex);
        }
    }

    private IReadOnlyList<AggregateBar> ParseAggregateChartResult(
        YahooChartResult chartResult, string symbol, DataGranularity granularity,
        DateOnly from, DateOnly to, CancellationToken ct)
    {
        if (chartResult.Timestamp is not { } timestamps ||
            chartResult.Indicators?.Quote is not [{ } quote] ||
            quote.Open?.Length != timestamps.Length || quote.High?.Length != timestamps.Length ||
            quote.Low?.Length != timestamps.Length || quote.Close?.Length != timestamps.Length ||
            (quote.Volume is not null && quote.Volume.Length != timestamps.Length))
            throw new DataProviderException($"Misaligned Yahoo intraday fields for {symbol} [{from}..{to}].");

        var rollUp = granularity == DataGranularity.Hour4;
        var timeframe = GetIntradaySpec(granularity).Timeframe;
        var interval = rollUp ? TimeSpan.FromHours(1) : granularity.ToTimeSpan();
        var windows = BuildSessionWindows(chartResult.Meta);
        var rows = new SortedDictionary<DateTimeOffset, AggregateBar>();
        var now = Clock.GetUtcNow();

        for (var i = 0; i < timestamps.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            var startTime = DateTimeOffset.FromUnixTimeSeconds(timestamps[i]);
            var sessionDate = GetExchangeLocalDate(startTime, chartResult.Meta);
            if (sessionDate < from || sessionDate > to)
                continue;

            var open = GetDecimalValue(quote.Open, i);
            var high = GetDecimalValue(quote.High, i);
            var low = GetDecimalValue(quote.Low, i);
            var close = GetDecimalValue(quote.Close, i);
            var volume = ReadVolume(quote.Volume, i, timestamps[i]);
            if (open is null || high is null || low is null || close is null ||
                !IsValidOhlc(open.Value, high.Value, low.Value, close.Value) ||
                low > Math.Min(open.Value, close.Value) || high < Math.Max(open.Value, close.Value))
                throw new DataProviderException($"Invalid Yahoo OHLC at {startTime:O}. Coverage rejected.");

            var sessionWindow = FindSessionWindow(startTime, windows, chartResult.Meta);
            if (rollUp && sessionWindow is null && windows.ContainsKey(sessionDate))
                throw new DataProviderException($"Yahoo hour outside the declared session at {startTime:O}.");
            var endTime = ResolveBarEndTime(startTime, interval, sessionWindow);
            var bar = new AggregateBar(
                Symbol: symbol.ToUpperInvariant(),
                StartTime: startTime,
                EndTime: endTime,
                Open: open.Value,
                High: high.Value,
                Low: low.Value,
                Close: close.Value,
                Volume: decimal.ToInt64(volume ?? 0),
                Vwap: 0m,
                TradeCount: 0,
                Timeframe: timeframe,
                Source: Name,
                SequenceNumber: startTime.ToUnixTimeSeconds())
            {
                ExactVolume = volume % 1m != 0m ? volume : null,
                IsPartial = endTime - startTime < interval || endTime > now,
                VolumeStatus = volume.HasValue ? VolumeAvailability.Available : VolumeAvailability.Unavailable,
                TradeCountUnavailable = true,
                VwapUnavailable = true
            };

            if (!rows.TryAdd(startTime, bar) && rows[startTime] != bar)
                throw new DataProviderException($"Conflicting Yahoo rows at {startTime:O}.");
        }

        if (!rollUp)
            return rows.Values.ToArray();

        // Never infer a new session from a gap. Without a declared period the
        // first observation anchors that exchange date, with an unverified tail.
        var output = new List<AggregateBar>();
        var groups = rows.Values.ToLookup(bar => (
            Date: GetExchangeLocalDate(bar.StartTime, chartResult.Meta),
            Window: FindSessionWindow(bar.StartTime, windows, chartResult.Meta)));
        foreach (var (date, periods) in windows)
        {
            if (date < from || date > to)
                continue;
            foreach (var period in periods)
            {
                if (period.Start < now && !groups.Contains((date, period)))
                    throw new DataProviderException($"Missing Yahoo session starting at {period.Start:O}.");
            }
        }

        foreach (var group in groups)
        {
            var expected = group.Key.Window?.Start ?? group.First().StartTime;
            var bucket = new List<AggregateBar>(4);
            foreach (var bar in group)
            {
                ct.ThrowIfCancellationRequested();
                if (bar.StartTime != expected)
                    throw new DataProviderException($"Expected Yahoo hour at {expected:O}, received {bar.StartTime:O}.");
                expected = bar.EndTime;
                bucket.Add(bar);
                if (bucket.Count == 4)
                {
                    output.Add(BuildRolledBar(bucket, group.Key.Window.HasValue && expected <= now));
                    bucket.Clear();
                }
            }

            if (group.Key.Window is { } session && expected < session.End && expected < now)
                throw new DataProviderException($"Missing Yahoo hour at {expected:O} before close {session.End:O}.");
            if (bucket.Count != 0)
                output.Add(BuildRolledBar(bucket, group.Key.Window?.End == expected && expected <= now));
        }
        return output;
    }

    internal static AggregateBar BuildRolledBar(IReadOnlyList<AggregateBar> sourceBars, bool covered = true)
    {
        var complete = covered && sourceBars.All(static bar => bar.TradedQuantity.HasValue);
        var volume = 0m;
        if (complete)
        {
            foreach (var row in sourceBars)
            {
                var quantity = row.TradedQuantity!.Value;
                var sum = volume + quantity;
                if (sum - volume != quantity || sum - quantity != volume)
                    throw new DataProviderException($"Inexact Yahoo aggregate quantity at {row.StartTime:O}.");
                volume = sum;
            }
        }
        if (volume > long.MaxValue)
            throw new DataProviderException($"Yahoo aggregate volume exceeds the supported range at {sourceBars[0].StartTime:O}.");
        var whole = decimal.ToInt64(volume);
        var hasVwap = volume > 0 && sourceBars.All(static bar =>
            bar.TradedQuantity == 0 || (!bar.VwapUnavailable && bar.Vwap > 0));
        var vwap = hasVwap ? sourceBars.Sum(static bar => bar.Vwap * bar.TradedQuantity!.Value) / volume : 0m;
        var hasCount = covered && sourceBars.All(static bar => !bar.TradeCountUnavailable);

        return new AggregateBar(
            Symbol: sourceBars[0].Symbol,
            StartTime: sourceBars[0].StartTime,
            EndTime: sourceBars[^1].EndTime,
            Open: sourceBars[0].Open,
            High: sourceBars.Max(static bar => bar.High),
            Low: sourceBars.Min(static bar => bar.Low),
            Close: sourceBars[^1].Close,
            Volume: whole,
            Vwap: vwap,
            TradeCount: hasCount ? sourceBars.Sum(static bar => bar.TradeCount) : 0,
            Timeframe: DomainAggregateTimeframe.Hour,
            Source: sourceBars[0].Source,
            SequenceNumber: sourceBars[0].StartTime.ToUnixTimeSeconds())
        {
            IsPartial = !covered || sourceBars.Count != 4 || sourceBars.Any(static bar => bar.IsPartial),
            VolumeStatus = complete ? VolumeAvailability.Available : VolumeAvailability.Unavailable,
            ExactVolume = volume == whole ? null : volume,
            VwapUnavailable = !hasVwap,
            TradeCountUnavailable = !hasCount
        };
    }

    private static decimal? ReadVolume(JsonElement[]? values, int index, long timestamp)
    {
        if (values is null || values[index].ValueKind == JsonValueKind.Null)
            return null;

        var raw = values[index];
        if (raw.ValueKind != JsonValueKind.Number || !raw.TryGetDecimal(out var quantity) ||
            quantity is < 0 or > long.MaxValue)
            throw new DataProviderException($"Invalid Yahoo volume at {timestamp}.");

        // TryGetDecimal rounds excessive scale, including tiny quantities to zero.
        // Require every significant fractional digit to survive conversion.
        var text = raw.GetRawText().AsSpan();
        var e = text.IndexOfAny('e', 'E');
        var exponent = 0;
        if (e >= 0)
        {
            if (!int.TryParse(text[(e + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out exponent))
                throw new DataProviderException($"Invalid Yahoo volume exponent at {timestamp}.");
            text = text[..e];
        }
        var point = text.IndexOf('.');
        var fraction = point < 0 ? 0 : text.Length - point - 1;
        var trailing = text.Length - text.TrimEnd('0').Length;
        if (fraction - (long)exponent - trailing > quantity.Scale)
            throw new DataProviderException($"Inexact Yahoo volume at {timestamp}.");
        return quantity;
    }

    private static decimal? GetDecimalValue(decimal?[]? array, int index)
        => array is null || index >= array.Length || array[index] is null ? null : array[index]!.Value;

    private static YahooIntervalSpec GetIntradaySpec(DataGranularity granularity)
        => granularity switch
        {
            DataGranularity.Minute1 => new YahooIntervalSpec("1m", 8, DomainAggregateTimeframe.Minute),
            DataGranularity.Minute5 => new YahooIntervalSpec("5m", 60, DomainAggregateTimeframe.Minute),
            DataGranularity.Minute15 => new YahooIntervalSpec("15m", 60, DomainAggregateTimeframe.Minute),
            DataGranularity.Minute30 => new YahooIntervalSpec("30m", 60, DomainAggregateTimeframe.Minute),
            DataGranularity.Hour1 or DataGranularity.Hour4 => new YahooIntervalSpec("60m", 730, DomainAggregateTimeframe.Hour),
            _ => throw new InvalidOperationException($"Yahoo Finance does not support {granularity.ToDisplayName()} intraday bars.")
        };

    private static Dictionary<DateOnly, List<SessionWindow>> BuildSessionWindows(YahooMeta? meta)
    {
        var windows = new Dictionary<DateOnly, List<SessionWindow>>();
        if (meta is null)
            return windows;

        var periods = meta.TradingPeriods;
        if (periods.ValueKind == JsonValueKind.Object && periods.TryGetProperty("regular", out var regular))
            periods = regular;
        if (periods.ValueKind == JsonValueKind.Array)
        {
            foreach (var container in periods.EnumerateArray())
            {
                if (container.ValueKind == JsonValueKind.Array)
                {
                    foreach (var period in container.EnumerateArray())
                        TryAddSessionWindow(windows, period, meta);
                }
                else
                {
                    TryAddSessionWindow(windows, container, meta);
                }
            }
        }

        if (meta.CurrentTradingPeriod.ValueKind == JsonValueKind.Object &&
            meta.CurrentTradingPeriod.TryGetProperty("regular", out var regularPeriod))
        {
            TryAddSessionWindow(windows, regularPeriod, meta);
        }

        return windows;
    }

    private static void TryAddSessionWindow(
        IDictionary<DateOnly, List<SessionWindow>> sessionWindows,
        JsonElement period,
        YahooMeta meta)
    {
        if (period.ValueKind != JsonValueKind.Object)
            return;

        if (!period.TryGetProperty("start", out var startProperty) || !startProperty.TryGetInt64(out var startUnix))
            return;

        if (!period.TryGetProperty("end", out var endProperty) || !endProperty.TryGetInt64(out var endUnix))
            return;

        var offsetSeconds = meta.GmtOffset;
        if (period.TryGetProperty("gmtoffset", out var offsetProperty) && offsetProperty.TryGetInt64(out var vendorOffset))
            offsetSeconds = vendorOffset;

        var start = DateTimeOffset.FromUnixTimeSeconds(startUnix);
        var end = DateTimeOffset.FromUnixTimeSeconds(endUnix);
        if (end <= start)
            return;

        var localDate = string.IsNullOrWhiteSpace(meta.ExchangeTimezoneName)
            ? GetExchangeLocalDate(start, offsetSeconds)
            : GetExchangeLocalDate(start, meta);
        if (!sessionWindows.TryGetValue(localDate, out var dayWindows))
        {
            dayWindows = new List<SessionWindow>();
            sessionWindows[localDate] = dayWindows;
        }

        if (dayWindows.Any(existing => existing.Start == start && existing.End == end))
            return;

        if (dayWindows.Any(existing => start < existing.End && end > existing.Start))
            throw new DataProviderException($"Conflicting Yahoo sessions at {start:O}.");

        dayWindows.Add(new SessionWindow(start, end));
    }

    private static SessionWindow? FindSessionWindow(
        DateTimeOffset startTime,
        IReadOnlyDictionary<DateOnly, List<SessionWindow>> sessionWindows,
        YahooMeta? meta)
    {
        var localDate = GetExchangeLocalDate(startTime, meta);
        if (!sessionWindows.TryGetValue(localDate, out var dayWindows))
            return null;

        foreach (var window in dayWindows)
        {
            if (startTime >= window.Start && startTime < window.End)
                return window;
        }

        return null;
    }

    private static DateOnly GetExchangeLocalDate(DateTimeOffset timestamp, YahooMeta? meta, long? fallbackOffsetSeconds = null)
    {
        var exchangeTimezoneName = meta?.ExchangeTimezoneName;
        if (!string.IsNullOrWhiteSpace(exchangeTimezoneName))
        {
            try
            {
                var exchangeTimeZone = TimeZoneInfo.FindSystemTimeZoneById(exchangeTimezoneName);
                return DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(timestamp, exchangeTimeZone).DateTime);
            }
            catch (TimeZoneNotFoundException)
            {
                // Older payloads and hosts may only support the supplied UTC offset.
            }
            catch (InvalidTimeZoneException)
            {
                // Fall back to the provider offset when zone rules are unavailable.
            }
        }

        return GetExchangeLocalDate(timestamp, meta?.GmtOffset ?? fallbackOffsetSeconds);
    }

    private static DateOnly GetExchangeLocalDate(DateTimeOffset timestamp, long? offsetSeconds)
    {
        if (!offsetSeconds.HasValue)
            return DateOnly.FromDateTime(timestamp.UtcDateTime);

        var localTime = timestamp.ToOffset(TimeSpan.FromSeconds(offsetSeconds.Value));
        return DateOnly.FromDateTime(localTime.DateTime);
    }

    private static DateTimeOffset ResolveBarEndTime(DateTimeOffset startTime, TimeSpan interval, SessionWindow? sessionWindow)
    {
        var defaultEnd = startTime + interval;
        if (!sessionWindow.HasValue)
            return defaultEnd;

        return defaultEnd > sessionWindow.Value.End
            ? sessionWindow.Value.End
            : defaultEnd;
    }

    private static bool TryExtractYahooErrorDescription(string? content, out string description)
    {
        description = string.Empty;
        if (string.IsNullOrWhiteSpace(content))
            return false;

        try
        {
            using var document = JsonDocument.Parse(content);
            if (document.RootElement.TryGetProperty("chart", out var chart) &&
                chart.TryGetProperty("error", out var error) &&
                error.ValueKind == JsonValueKind.Object &&
                error.TryGetProperty("description", out var chartDescription) &&
                chartDescription.ValueKind == JsonValueKind.String)
            {
                description = chartDescription.GetString() ?? string.Empty;
                return !string.IsNullOrWhiteSpace(description);
            }

            return TryExtractDescriptionRecursive(document.RootElement, out description);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryExtractDescriptionRecursive(JsonElement element, out string description)
    {
        description = string.Empty;

        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    if (property.NameEquals("description") && property.Value.ValueKind == JsonValueKind.String)
                    {
                        description = property.Value.GetString() ?? string.Empty;
                        if (!string.IsNullOrWhiteSpace(description))
                            return true;
                    }

                    if (TryExtractDescriptionRecursive(property.Value, out description))
                        return true;
                }

                break;

            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    if (TryExtractDescriptionRecursive(item, out description))
                        return true;
                }

                break;
        }

        return false;
    }

    private readonly record struct YahooIntervalSpec(string Interval, int MaxDaysPerRequest, DomainAggregateTimeframe Timeframe);

    private readonly record struct SessionWindow(DateTimeOffset Start, DateTimeOffset End);

    private sealed class YahooChartResponse
    {
        [JsonPropertyName("chart")]
        public YahooChart? Chart { get; set; }
    }

    private sealed class YahooChart
    {
        [JsonPropertyName("error")]
        public JsonElement Error { get; set; }

        [JsonPropertyName("result")]
        public List<YahooChartResult>? Result { get; set; }
    }

    private sealed class YahooChartResult
    {
        [JsonPropertyName("meta")]
        public YahooMeta? Meta { get; set; }

        private long[]? _timestamp;

        [JsonIgnore]
        public bool HasTimestampField { get; private set; }

        [JsonPropertyName("timestamp")]
        public long[]? Timestamp
        {
            get => _timestamp;
            set
            {
                HasTimestampField = true;
                _timestamp = value;
            }
        }

        [JsonPropertyName("events")]
        public YahooEvents? Events { get; set; }

        [JsonPropertyName("indicators")]
        public YahooIndicators? Indicators { get; set; }
    }

    private sealed class YahooMeta
    {
        [JsonPropertyName("symbol")]
        public string? Symbol { get; set; }

        [JsonPropertyName("dataGranularity")]
        public string? DataGranularity { get; set; }

        [JsonPropertyName("exchangeTimezoneName")]
        public string? ExchangeTimezoneName { get; set; }

        [JsonPropertyName("gmtoffset")]
        public long? GmtOffset { get; set; }

        [JsonPropertyName("tradingPeriods")]
        public JsonElement TradingPeriods { get; set; }

        [JsonPropertyName("currentTradingPeriod")]
        public JsonElement CurrentTradingPeriod { get; set; }
    }

    private sealed class YahooEvents
    {
        [JsonPropertyName("dividends")]
        public Dictionary<string, YahooDividend>? Dividends { get; set; }

        [JsonPropertyName("splits")]
        public Dictionary<string, YahooSplit>? Splits { get; set; }
    }

    private sealed class YahooDividend
    {
        [JsonPropertyName("amount")]
        public decimal? Amount { get; set; }

        [JsonPropertyName("date")]
        public long? Date { get; set; }
    }

    private sealed class YahooSplit
    {
        [JsonPropertyName("date")]
        public long? Date { get; set; }

        [JsonPropertyName("numerator")]
        public decimal? Numerator { get; set; }

        [JsonPropertyName("denominator")]
        public decimal? Denominator { get; set; }

        [JsonPropertyName("splitRatio")]
        public string? SplitRatio { get; set; }
    }

    private sealed class YahooIndicators
    {
        [JsonPropertyName("quote")]
        public List<YahooQuote>? Quote { get; set; }

        [JsonPropertyName("adjclose")]
        public List<YahooAdjClose>? AdjClose { get; set; }
    }

    private sealed class YahooQuote
    {
        [JsonPropertyName("open")]
        public decimal?[]? Open { get; set; }

        [JsonPropertyName("high")]
        public decimal?[]? High { get; set; }

        [JsonPropertyName("low")]
        public decimal?[]? Low { get; set; }

        [JsonPropertyName("close")]
        public decimal?[]? Close { get; set; }

        [JsonPropertyName("volume")]
        public JsonElement[]? Volume { get; set; }
    }

    private sealed class YahooAdjClose
    {
        [JsonPropertyName("adjclose")]
        public decimal?[]? AdjClose { get; set; }
    }
}
