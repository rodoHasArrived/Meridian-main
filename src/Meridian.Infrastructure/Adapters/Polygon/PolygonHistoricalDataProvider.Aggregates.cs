using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.Integrity;
using Meridian.Core.Exceptions;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.ProviderSdk;
using Meridian.ProviderSdk.Declarative;

namespace Meridian.Infrastructure.Adapters.Polygon;

internal sealed class PolygonRejectedException(string code, string symbol, string status = "invalid")
    : DataProviderException($"Polygon aggregate refusal ({code}) for {symbol}.", "polygon", symbol)
{
    public string Code => code;
    public string Status => status;
    public HistoricalAcquisitionAttestation? Attestation { get; set; }
}

public sealed partial class PolygonHistoricalDataProvider
{
    private readonly IDeclarativeInstrumentWindowSource? _windowSource;
    private readonly IDeclarativeConnectorEvidenceStore? _evidence;
    private readonly TimeProvider _clock;
    private static readonly TimeZoneInfo Eastern = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
    private static readonly DateOnly OvernightStart = UsEquityTradeDate.FirstOvernightDate;

    public override async Task<IReadOnlyList<HistoricalBar>> GetDailyBarsAsync(
        string symbol, DateOnly? from, DateOnly? to, CancellationToken ct = default)
        => (await AcquireDailyBarsAsync(symbol, from, to, ct).ConfigureAwait(false)).Bars;

    public Task<HistoricalDailyBarAcquisition> AcquireDailyBarsAsync(
        string symbol, DateOnly? from, DateOnly? to, CancellationToken ct = default)
        => AcquireResolvedDailyAsync(symbol, symbol, from, to, ct);

    internal async Task<HistoricalDailyBarAcquisition> AcquireResolvedDailyAsync(
        string symbol, string fallback, DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        var result = await AcquireAggregatesAsync(symbol, "1day", (1, "day"), from, to, ct, fallback).ConfigureAwait(false);
        return new(result.Bars.Select(b => b.ToHistoricalBar()).ToArray(), result.Attestation);
    }

    public override async Task<IReadOnlyList<AdjustedHistoricalBar>> GetAdjustedDailyBarsAsync(
        string symbol, DateOnly? from, DateOnly? to, CancellationToken ct = default)
        => (await AcquireAggregatesAsync(symbol, "1day", (1, "day"), from, to, ct).ConfigureAwait(false)).Bars;

    internal async Task<IReadOnlyList<AdjustedHistoricalBar>> GetResolvedAdjustedDailyAsync(
        string symbol, string fallback, DateOnly? from, DateOnly? to, CancellationToken ct)
        => (await AcquireAggregatesAsync(symbol, "1day", (1, "day"), from, to, ct, fallback).ConfigureAwait(false)).Bars;

    public async Task<IReadOnlyList<AdjustedHistoricalBar>> GetIntradayBarsAsync(
        string symbol, string interval, DateOnly? from, DateOnly? to, CancellationToken ct = default)
        => (await AcquireIntradayBarsAsync(symbol, interval, from, to, ct).ConfigureAwait(false)).Bars;

    public Task<(IReadOnlyList<AdjustedHistoricalBar> Bars, HistoricalAcquisitionAttestation Attestation)> AcquireIntradayBarsAsync(
        string symbol, string interval, DateOnly? from, DateOnly? to, CancellationToken ct = default)
        => AcquireAggregatesAsync(symbol, interval, ParseInterval(interval), from, to, ct);

    /// <summary>Raw minute prices are comparable to live publications. Never substitute adjusted history.</summary>
    public Task<(IReadOnlyList<AdjustedHistoricalBar> Bars, HistoricalAcquisitionAttestation Attestation)> AcquireRawMinutesAsync(
        string symbol, DateOnly tradingDate, CancellationToken ct = default) =>
        AcquireAggregatesAsync(symbol, "1min", (1, "minute"), tradingDate, tradingDate, ct, adjusted: false);

    private async Task<(IReadOnlyList<AdjustedHistoricalBar> Bars, HistoricalAcquisitionAttestation Attestation)> AcquireAggregatesAsync(
        string symbol, string interval, (int Size, string Unit) window, DateOnly? from, DateOnly? to, CancellationToken ct, string? fallback = null, bool adjusted = true)
    {
        ThrowIfDisposed();
        ct.ThrowIfCancellationRequested();
        ValidateSymbol(symbol);
        if (string.IsNullOrEmpty(_apiKey))
            throw new InvalidOperationException("Polygon API key is required.");

        var canonical = NormalizeSymbol(symbol);
        var daily = window.Unit == "day";
        var accessRequest = daily ? "daily bars" : "intraday bars";
        var requestedAt = _clock.GetUtcNow();
        var today = UsEquityTradeDate.Resolve(requestedAt);
        var end = to ?? today;
        var start = from ?? (daily ? end.AddYears(-2) : end.AddMonths(-1));
        if (start > end)
            throw new ArgumentException("Polygon aggregate date range is reversed.");

        var map = DeclarativeInstrumentMap.PassThrough;
        if (_windowSource is not null)
        {
            var windows = await _windowSource.GetWindowsAsync(canonical, ["polygon", "massive"], ct).ConfigureAwait(false);
            map = map.Combine(windows, []) ?? throw new PolygonRejectedException("ambiguous-instrument", canonical);
        }
        var resolution = map.Resolve(canonical, start, end);
        var budget = new PageBudget();
        var pages = new List<HistoricalAggregatePage>();
        var seen = new Dictionary<long, PolygonAggregate>();
        var bars = new List<AdjustedHistoricalBar>();
        var duplicates = 0;
        var duration = window.Unit switch
        {
            "minute" => TimeSpan.FromMinutes(window.Size),
            "hour" => TimeSpan.FromHours(window.Size),
            _ => TimeSpan.FromDays(1)
        };

        try
        {
            if (!resolution.CanServe || resolution.Unresolved.Count != 0)
                throw new PolygonRejectedException("unresolved-instrument", canonical, "partial");

            foreach (var segment in resolution.Segments)
            {
                var native = resolution.Status == "pass-through" && fallback is not null
                    ? NormalizeSymbol(fallback) : segment.ProviderSymbol;
                if (native is "." or ".." || native.Contains(':') || native.Length > 128)
                    throw new PolygonRejectedException("invalid-instrument", canonical);
                var path = FormattableString.Invariant($"{window.Size}/{window.Unit}");
                // Massive interprets the wire dates as trade dates. From 7 December
                // 2026 each date already includes the prior evening's session.
                var wireFrom = segment.From;
                var url = FormattableString.Invariant($"{BaseUrl}/v2/aggs/ticker/{Uri.EscapeDataString(native)}/range/{path}/{wireFrom:yyyy-MM-dd}/{segment.To:yyyy-MM-dd}?adjusted={(adjusted ? "true" : "false")}&sort=asc&limit=50000");
                var rows = await GetAllPagesAsync<PolygonAggregate>(url, canonical, accessRequest, ct, budget, (page, digest) =>
                {
                    if (!SafeField(page.RequestId) || !SafeField(page.Ticker) || !SafeField(page.Status))
                        throw new PolygonRejectedException("invalid-page-metadata", canonical);
                    pages.Add(new(page.Ticker ?? "", page.RequestId, page.Status ?? "", page.Adjusted, page.QueryCount,
                        page.ResultsCount, interval, path, segment.From, segment.To, digest)
                    {
                        // The raw request specifies the whole trade date on the stocks endpoint.
                        // The server reports the delay separately in the response status.
                        MinuteRequest = adjusted ? null : new("stocks", HistoricalPriceBasis.Raw, null, null,
                            pages.Count + 1, string.IsNullOrWhiteSpace(page.NextUrl), budget.LastRequestAt, budget.LastResponseAt)
                    });
                    if (page.Ticker != native)
                        throw new PolygonRejectedException("wrong-instrument", canonical);
                    if (page.Status is not ("OK" or "DELAYED") || page.ResultsCount != (page.Results?.Count ?? 0)
                        || page.QueryCount is null or < 0 or > 50_000 || page.QueryCount < page.ResultsCount)
                        throw new PolygonRejectedException("invalid-status-or-count", canonical);
                    if (page.Adjusted != adjusted)
                        throw new PolygonRejectedException(page.Adjusted is null ? "unknown-adjustment"
                            : adjusted ? "unadjusted response to adjusted request" : "adjusted response to raw request", canonical);
                    if (page.QueryCount == 50_000 && page.NextUrl is null)
                        throw new PolygonRejectedException("base-aggregate-limit", canonical, "partial");
                }, observeMinuteRequest: !adjusted).ConfigureAwait(false);

                foreach (var row in rows)
                {
                    ct.ThrowIfCancellationRequested();
                    if (row is null || row.Timestamp is < 0 or > 253402300799999)
                        throw new PolygonRejectedException("invalid-timestamp", canonical);
                    var instant = DateTimeOffset.FromUnixTimeMilliseconds(row.Timestamp);
                    var local = TimeZoneInfo.ConvertTime(instant, Eastern);
                    var time = local.TimeOfDay;
                    var session = UsEquityTradeDate.Resolve(instant);
                    if (daily && instant != UsEquityTradeDate.StartUtc(session)
                        || !daily && (row.Timestamp % 60_000 != 0 || time.Minutes % Math.Min(duration.TotalMinutes, 60) != 0))
                        throw new PolygonRejectedException("invalid-window-start", canonical);
                    if (session < segment.From || session > segment.To)
                    {
                        if (daily)
                            throw new PolygonRejectedException("out-of-window", canonical);
                        continue;
                    }

                    if (!IsValidOhlc(row.Open, row.High, row.Low, row.Close)
                        || row.High < Math.Max(row.Open, row.Close) || row.Low > Math.Min(row.Open, row.Close)
                        || row.Volume is not { } volume || volume < 0)
                        throw new PolygonRejectedException("invalid-ohlcv", canonical, "partial");

                    long key = daily ? session.DayNumber : row.Timestamp;
                    if (!seen.TryAdd(key, row))
                    {
                        // Record equality includes native timestamp, VWAP, transaction count and OTC flag.
                        if (seen[key] != row)
                            throw new PolygonRejectedException("conflicting-observation", canonical);
                        duplicates++;
                        continue;
                    }
                    if (row.VWAP < 0 || row.NumberOfTrades < 0)
                        throw new PolygonRejectedException(adjusted ? "invalid-measurement" : "invalid-raw-measurement", canonical);
                    if (!adjusted)
                    {
                        bars.Add(new AdjustedHistoricalBar(canonical, session, row.Open, row.High, row.Low, row.Close,
                            volume, Name, key, PriceBasis: HistoricalPriceBasis.Raw)
                        {
                            AggregateWindow = new(instant, interval, duration, ClassifySession(time, session), false)
                            { Vwap = row.VWAP, TradeCount = row.NumberOfTrades }
                        });
                        continue;
                    }
                    bars.Add(new AdjustedHistoricalBar(canonical, session, row.Open, row.High, row.Low, row.Close,
                        volume, Name, key, row.Open, row.High, row.Low, row.Close, volume,
                        PriceBasis: DeclaredDailyPriceBasis, AdjustedPriceBasis: DeclaredDailyPriceBasis)
                    {
                        AggregateWindow = daily && session >= OvernightStart
                            ? new(instant, interval, TimeSpan.FromHours(23), "daily", false)
                            {
                                VolumeSession = "full",
                                PriceSession = "regular",
                                VwapSession = "regular",
                                TradeCount = row.NumberOfTrades,
                                Vwap = row.VWAP
                            }
                            : new(instant, interval, duration, daily ? "daily" : ClassifySession(time, session), false)
                            { Vwap = row.VWAP, TradeCount = row.NumberOfTrades }
                    });
                }
            }
        }
        catch (PolygonRejectedException ex)
        {
            ex.Attestation = await AttestAsync(ex.Code).ConfigureAwait(false);
            throw;
        }

        ct.ThrowIfCancellationRequested();
        bars.Sort((left, right) => left.SequenceNumber.CompareTo(right.SequenceNumber));
        var delayed = budget.Delayed;
        if (daily || delayed)
        {
            var availableThrough = delayed ? requestedAt.AddMinutes(-15) : requestedAt;
            for (var i = 0; i < bars.Count; i++)
            {
                var bar = bars[i];
                var period = bar.AggregateWindow!;
                // The 23-hour consolidated window ends at 20:00 Eastern. Earlier
                // daily bars use the next New York midnight, including DST changes.
                var partial = daily && (bar.SessionDate >= OvernightStart
                    ? availableThrough < period.StartUtc + period.Duration
                    : bar.SessionDate >= UsEquityTradeDate.CalendarDate(availableThrough));
                bars[i] = bar with { AggregateWindow = period with { Delayed = delayed, IsPartial = partial } };
            }
        }
        var receipt = await AttestAsync(null).ConfigureAwait(false);
        if (pages.Count != 0)
            RecordHistoricalAccess(accessRequest, refusal: null, budget.LastResponseAt, budget.Delayed);
        return (bars, receipt);

        async Task<HistoricalAcquisitionAttestation> AttestAsync(string? refusal)
        {
            var state = refusal is not null ? HistoricalAcquisitionCompleteness.Partial
                : bars.Count == 0 ? HistoricalAcquisitionCompleteness.Empty : HistoricalAcquisitionCompleteness.Complete;
            var codes = new Dictionary<string, int>();
            if (refusal is not null)
                codes.Add(refusal, 1);
            var attestation = new HistoricalAcquisitionAttestation(Name, state, budget.Rows,
                refusal is null ? bars.Count : 0, refusal is null ? 0 : budget.Rows - duplicates, duplicates,
                codes, refusal is null ? [] : resolution.Unresolved.Count > 0
                    ? resolution.Unresolved.Select(gap => new HistoricalAcquisitionGap(gap.From, gap.To, refusal)).ToArray()
                    : [new(start, end, refusal)], HistoricalEvidenceRetention.NotRetained)
            {
                AggregatePages = pages.ToArray(),
                AdmittedMinuteDigest = !adjusted && refusal is null ? HistoricalMinuteRequest.DigestRows(bars) : null
            };
            if (daily && refusal is null)
                attestation = HistoricalAcquisitionEvidence.WithOpenDays(attestation,
                    bars.Where(static b => b.AggregateWindow is { IsPartial: true }).Select(static b => b.SessionDate));
            if (!daily || _evidence is null)
                return attestation;
            return await RetainDailyAsync(attestation, canonical, start, end, map, refusal is null ? bars : [], ct).ConfigureAwait(false);
        }
    }

    private bool SafeField(string? value) => value is null || value.Length <= 128 &&
        !value.Any(char.IsControl) && !value.Contains(_apiKey!, StringComparison.Ordinal) &&
        !value.Contains(Uri.EscapeDataString(_apiKey!), StringComparison.OrdinalIgnoreCase);

    private static string ClassifySession(TimeSpan time, DateOnly session) => time.TotalMinutes switch
    {
        < 240 or >= 1260 => session >= OvernightStart ? "overnight" : "unknown",
        < 570 => "pre-market",
        < 960 => "regular",
        < 1200 => "after-hours",
        _ => "unknown"
    };

    private async Task<HistoricalAcquisitionAttestation> RetainDailyAsync(
        HistoricalAcquisitionAttestation result, string symbol, DateOnly from, DateOnly to,
        DeclarativeInstrumentMap map, IReadOnlyList<AdjustedHistoricalBar> bars, CancellationToken ct)
    {
        const string definition = "compiled:polygon/aggs-v2/1/day?adjusted=true;ET-20261207;whole-volume;strict-v1";
        const string environment = "compiled";
        var definitionRevision = "sha256:" + Sha256Digest.ComputeUtf8(definition);
        var settings = DeclarativeConnectorEvidence.ComputeInstanceSettings(map, null);
        var revision = DeclarativeConnectorEvidence.ComputeInstanceRevision(
            definitionRevision, Name, BaseUrl, environment, null, Priority, false, settings);
        var now = _clock.GetUtcNow();
        var pages = result.AggregatePages!;
        var basis = pages.Count != 0 && pages.All(p => p.Adjusted == true)
            ? DeclaredDailyPriceBasis : HistoricalPriceBasis.Unknown;
        var receipt = new DeclarativeAcquisitionReceipt(
            DeclarativeConnectorEvidence.ReceiptSchemaVersion, "", Name, Name, "aggs-v2", definitionRevision,
            revision, environment, symbol, string.Join(",", pages.Select(p => p.NativeTicker).Distinct()), from, to,
            result.RowsRejected > 0 || result.RejectionsByCode.Count != 0 ? "rejected" :
                result.Completeness == HistoricalAcquisitionCompleteness.Partial ? "partial" : bars.Count == 0 ? "empty" : "complete",
            pages.Count, result.RowsReceived, result.RowsAdmitted, result.DuplicateRowsCollapsed, result.RowsRejected,
            result.RejectionsByCode, [], bars.FirstOrDefault()?.SessionDate, bars.LastOrDefault()?.SessionDate,
            basis, string.Empty, DeclarativeConnectorEvidence.ComputeBarsDigest(bars.Select(b => b.ToHistoricalBar())),
            DeclarativeConnectorEvidence.ComputeResponseDigest(pages.Select(p => p.ResponseDigest)), now)
        { AggregatePages = pages };
        try
        {
            await _evidence!.RetainRevisionAsync(new(revision, Name, Name, "aggs-v2", definitionRevision, definition,
                BaseUrl, environment, null, Priority, false, DeclaredDailyPriceBasis, string.Empty, now, settings), ct).ConfigureAwait(false);
            var sealedReceipt = DeclarativeConnectorEvidence.Seal(receipt);
            await _evidence.AppendReceiptAsync(sealedReceipt, ct).ConfigureAwait(false);
            return result with { Evidence = HistoricalEvidenceRetention.Retained, ReceiptId = sealedReceipt.ReceiptId, Revision = revision };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warning("Polygon acquisition evidence retention failed ({Failure})", ex.GetType().Name);
            return result with { Evidence = HistoricalEvidenceRetention.Failed, Revision = revision };
        }
    }
}
