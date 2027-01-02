using Actions = Meridian.FSharp.Ledger.CorporateActions;

namespace Meridian.Backtesting;

/// <summary>
/// Immutable corporate-action adjustment prepared from one complete historical-bar snapshot and
/// one captured Security Master query result, bounded by an economic effective-through time.
/// </summary>
public sealed class CorporateActionAdjustmentPlan
{
    private readonly AdjustmentStep[] _steps;
    private readonly HistoricalPriceBasis _outputPriceBasis;
    private readonly IReadOnlyDictionary<BarKey, HistoricalBar>? _legacyAdjustedBars;

    internal CorporateActionAdjustmentPlan(
        string ticker,
        DateTimeOffset effectiveThroughUtc,
        string contentVersion,
        int barCount,
        IEnumerable<(DateOnly ExDate, decimal SplitDivisor, decimal DividendFactor)> steps,
        CorporateActionInformation? information = null,
        IReadOnlyList<CorporateActionDecision>? decisions = null)
    {
        Ticker = ticker;
        EffectiveThroughUtc = effectiveThroughUtc.ToUniversalTime();
        ContentVersion = contentVersion;
        BarCount = barCount;
        Evidence = new(Ticker, EffectiveThroughUtc, information ?? CorporateActionInformation.EndOfPeriodRestated,
            contentVersion, decisions ?? []);
        _steps = steps
            .Select(static step => new AdjustmentStep(step.ExDate, step.SplitDivisor, step.DividendFactor))
            .OrderBy(static step => step.ExDate)
            .ToArray();
        var hasSplits = _steps.Any(static step => step.SplitDivisor != 1m);
        var hasDividends = _steps.Any(static step => step.DividendFactor != 1m);
        _outputPriceBasis = (hasSplits, hasDividends) switch
        {
            (true, true) => HistoricalPriceBasis.FullyAdjusted,
            (true, false) => HistoricalPriceBasis.SplitAdjusted,
            (false, true) => HistoricalPriceBasis.DividendAdjusted,
            _ => HistoricalPriceBasis.Raw
        };
    }

    private CorporateActionAdjustmentPlan(
        string ticker,
        DateTimeOffset effectiveThroughUtc,
        string contentVersion,
        IReadOnlyList<HistoricalBar> originalBars,
        IReadOnlyList<HistoricalBar> adjustedBars)
        : this(ticker, effectiveThroughUtc, contentVersion, originalBars.Count, [])
    {
        var adjustedByBar = new Dictionary<BarKey, HistoricalBar>(originalBars.Count);
        for (var index = 0; index < originalBars.Count; index++)
            adjustedByBar[BarKey.From(originalBars[index])] = adjustedBars[index];
        _legacyAdjustedBars = adjustedByBar;
    }

    public string Ticker { get; }
    /// <summary>
    /// Economic cutoff for action effective dates. This does not claim transaction-time
    /// reconstruction of Security Master revisions.
    /// </summary>
    public DateTimeOffset EffectiveThroughUtc { get; }
    public string ContentVersion { get; }
    public CorporateActionPlanEvidence Evidence { get; }
    public int BarCount { get; }

    /// <summary>Applies this plan to one bar from the captured history.</summary>
    public HistoricalBar Apply(HistoricalBar bar)
    {
        ArgumentNullException.ThrowIfNull(bar);
        if (_legacyAdjustedBars is not null)
        {
            return _legacyAdjustedBars.TryGetValue(BarKey.From(bar), out var adjusted)
                ? adjusted
                : throw new InvalidOperationException("The historical bar, including its price basis, does not belong to the captured adjustment plan.");
        }

        if (_steps.Length == 0)
            return bar;

        RequireRawPriceBasis(bar);

        var splitDivisor = 1m;
        var dividendFactor = 1m;
        foreach (var step in _steps)
        {
            if (step.ExDate <= bar.SessionDate)
                continue;

            splitDivisor *= step.SplitDivisor;
            dividendFactor *= step.DividendFactor;
        }

        // Every row belongs to the same declared adjustment regime, including rows whose
        // factor is one on/after the last action and histories whose split ratios net to one.
        // Adjust the measurement before projecting to whole shares. A reverse split
        // can create a fraction even when the original quantity was an integer.
        var quantity = bar.TradedQuantity * splitDivisor;
        var whole = decimal.ToInt64(quantity ?? 0m);
        var adjustedBar = Actions.AdjustBar(bar.Open, bar.High, bar.Low, bar.Close, 0L, splitDivisor, dividendFactor);
        return new HistoricalBar(
            Symbol: bar.Symbol,
            SessionDate: bar.SessionDate,
            Open: adjustedBar.Open,
            High: adjustedBar.High,
            Low: adjustedBar.Low,
            Close: adjustedBar.Close,
            Volume: whole,
            Source: bar.Source,
            SequenceNumber: bar.SequenceNumber,
            PriceBasis: _outputPriceBasis)
        {
            VolumeStatus = bar.VolumeStatus,
            ExactVolume = quantity == whole ? null : quantity,
            // An observed VWAP belongs to the unadjusted price scale. Keep
            // counts and session provenance without manufacturing a model VWAP.
            AggregateWindow = bar.AggregateWindow is { } window && (splitDivisor != 1m || dividendFactor != 1m)
                ? window with { Vwap = null }
                : bar.AggregateWindow
        };
    }

    /// <summary>
    /// Creates a plan from an original captured bar window and the corresponding adjusted window.
    /// This factory lets external adjustment-service implementations provide a native prepared
    /// result without exposing mutable adjustment steps.
    /// </summary>
    public static CorporateActionAdjustmentPlan FromAdjustedBars(
        string ticker,
        DateTimeOffset effectiveThroughUtc,
        IReadOnlyList<HistoricalBar> originalBars,
        IReadOnlyList<HistoricalBar> adjustedBars)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ticker);
        ArgumentNullException.ThrowIfNull(originalBars);
        ArgumentNullException.ThrowIfNull(adjustedBars);
        if (adjustedBars.Count != originalBars.Count)
        {
            throw new InvalidOperationException(
                $"Legacy corporate-action adjuster returned {adjustedBars.Count} bars for {originalBars.Count} inputs.");
        }

        using var hash = CorporateActionContentHasher.Create();
        CorporateActionContentHasher.AppendValue(hash, ticker.Trim().ToUpperInvariant());
        CorporateActionContentHasher.AppendValue(
            hash,
            effectiveThroughUtc.ToUniversalTime().Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture));
        for (var index = 0; index < originalBars.Count; index++)
        {
            if (originalBars[index] != adjustedBars[index])
            {
                RequireRawPriceBasis(originalBars[index]);
                if (adjustedBars[index].PriceBasis is not (HistoricalPriceBasis.SplitAdjusted or
                    HistoricalPriceBasis.DividendAdjusted or HistoricalPriceBasis.FullyAdjusted))
                    throw new InvalidOperationException("A changed corporate-action bar requires an explicit adjusted price basis.");
            }
            CorporateActionContentHasher.AppendBar(hash, originalBars[index]);
            CorporateActionContentHasher.AppendBar(hash, adjustedBars[index]);
        }

        return new CorporateActionAdjustmentPlan(
            ticker.Trim().ToUpperInvariant(),
            effectiveThroughUtc,
            CorporateActionContentHasher.Complete(hash),
            originalBars,
            adjustedBars);
    }

    internal static void RequireRawPriceBasis(HistoricalBar bar)
    {
        if (bar.PriceBasis != HistoricalPriceBasis.Raw)
            throw new InvalidOperationException($"Corporate-action price adjustment requires explicitly raw historical bars with PriceBasis.Raw; {bar.Symbol} on {bar.SessionDate:yyyy-MM-dd} has {bar.PriceBasis} prices.");
    }

    private readonly record struct AdjustmentStep(
        DateOnly ExDate,
        decimal SplitDivisor,
        decimal DividendFactor);

    private readonly record struct BarKey(
        string Symbol,
        DateOnly SessionDate,
        decimal Open,
        decimal High,
        decimal Low,
        decimal Close,
        long Volume,
        string? Source,
        long SequenceNumber,
        bool? IsAdjusted,
        HistoricalPriceBasis PriceBasis,
        decimal? ExactVolume,
        VolumeAvailability VolumeStatus,
        string Measurements)
    {
        public static BarKey From(HistoricalBar bar) => new(
            bar.Symbol,
            bar.SessionDate,
            bar.Open,
            bar.High,
            bar.Low,
            bar.Close,
            bar.Volume,
            bar.Source,
            bar.SequenceNumber,
            bar.IsAdjusted,
            bar.PriceBasis,
            bar.ExactVolume,
            bar.VolumeStatus,
            bar.AggregateWindow?.MeasurementIdentitySuffix() ?? string.Empty);
    }
}

/// <summary>Length-prefixed incremental SHA-256 writer for corporate-action plans.</summary>
internal static class CorporateActionContentHasher
{
    public static System.Security.Cryptography.IncrementalHash Create()
        => System.Security.Cryptography.IncrementalHash.CreateHash(
            System.Security.Cryptography.HashAlgorithmName.SHA256);

    public static void AppendBar(
        System.Security.Cryptography.IncrementalHash hash,
        HistoricalBar bar)
    {
        var invariant = System.Globalization.CultureInfo.InvariantCulture;
        AppendValue(hash, bar.Symbol);
        AppendValue(hash, bar.SessionDate.ToString("yyyy-MM-dd", invariant));
        AppendValue(hash, bar.Open.ToString("G29", invariant));
        AppendValue(hash, bar.High.ToString("G29", invariant));
        AppendValue(hash, bar.Low.ToString("G29", invariant));
        AppendValue(hash, bar.Close.ToString("G29", invariant));
        AppendValue(hash, bar.Volume.ToString(invariant));
        AppendValue(hash, bar.Source);
        AppendValue(hash, bar.SequenceNumber.ToString(invariant));
        AppendValue(hash, bar.IsAdjusted switch
        {
            true => "true",
            false => "false",
            null => null
        });
        // Legacy Unknown rows keep their original bytes. A precise declaration is new
        // evidence even when its prices equal the legacy values or its adjustment factor is one.
        if (bar.PriceBasis != HistoricalPriceBasis.Unknown)
        {
            AppendValue(hash, "price-basis-v1");
            AppendValue(hash, ((int)bar.PriceBasis).ToString(invariant));
        }
        if (bar.VolumeStatus != VolumeAvailability.Available)
        {
            AppendValue(hash, "volume-status-v1");
            AppendValue(hash, bar.VolumeStatus.ToString());
        }
        if (bar.ExactVolume is { } exactVolume)
        {
            AppendValue(hash, "exact-volume-v1");
            AppendValue(hash, exactVolume.ToString("G29", invariant));
        }
        if (bar.AggregateWindow?.MeasurementIdentitySuffix() is { Length: > 0 } measurements)
        {
            AppendValue(hash, "window-measurements-v1");
            AppendValue(hash, measurements);
        }
    }

    public static void AppendValue(
        System.Security.Cryptography.IncrementalHash hash,
        string? value)
    {
        ArgumentNullException.ThrowIfNull(hash);
        if (value is null)
        {
            Span<byte> nullLength = stackalloc byte[sizeof(int)];
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(nullLength, -1);
            hash.AppendData(nullLength);
            return;
        }

        var encoding = System.Text.Encoding.UTF8;
        var byteCount = encoding.GetByteCount(value);
        Span<byte> encodedLength = stackalloc byte[sizeof(int)];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(encodedLength, byteCount);
        hash.AppendData(encodedLength);
        if (byteCount == 0)
            return;

        byte[]? rented = null;
        try
        {
            Span<byte> buffer = byteCount <= 512
                ? stackalloc byte[byteCount]
                : (rented = System.Buffers.ArrayPool<byte>.Shared.Rent(byteCount));
            encoding.GetBytes(value, buffer);
            hash.AppendData(buffer[..byteCount]);
        }
        finally
        {
            if (rented is not null)
                System.Buffers.ArrayPool<byte>.Shared.Return(rented);
        }
    }

    public static string Complete(System.Security.Cryptography.IncrementalHash hash)
    {
        ArgumentNullException.ThrowIfNull(hash);
        return $"sha256:{Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant()}";
    }
}

/// <summary>
/// Service for adjusting historical bar prices and volumes for corporate actions (stock splits and dividends).
/// </summary>
public interface ICorporateActionAdjustmentService
{
    /// <summary>Older implementations can only provide end-of-period restatements.</summary>
    Task<CorporateActionAdjustmentPlan> PrepareResearchAsync(
        IReadOnlyList<HistoricalBar> bars,
        string ticker,
        DateTimeOffset effectiveThroughUtc,
        CorporateActionInformation information,
        CancellationToken ct = default)
        => information.RecordedThroughUtc is null
            ? PrepareAsync(bars, ticker, effectiveThroughUtc, ct)
            : throw new NotSupportedException("This adjuster cannot enforce a corporate-action record-time cutoff.");

    /// <summary>
    /// The same plan for the security the caller already bound to <paramref name="ticker"/>. On the last day the
    /// ticker can name nobody, although one security held it in the window. A null
    /// <paramref name="securityId"/>, and an implementation without this method, look the ticker up instead.
    /// </summary>
    Task<CorporateActionAdjustmentPlan> PrepareForSecurityAsync(
        IReadOnlyList<HistoricalBar> bars,
        string ticker,
        Guid? securityId,
        DateTimeOffset effectiveThroughUtc,
        CorporateActionInformation information,
        CancellationToken ct = default)
        => PrepareResearchAsync(bars, ticker, effectiveThroughUtc, information, ct);

    /// <summary>
    /// Prepares one immutable adjustment from complete price history and one captured action-query
    /// result at a caller-supplied economic cutoff. Implementations must override this method so
    /// actions outside that boundary cannot enter the prepared plan.
    /// </summary>
    Task<CorporateActionAdjustmentPlan> PrepareAsync(
        IReadOnlyList<HistoricalBar> bars,
        string ticker,
        DateTimeOffset effectiveThroughUtc,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(bars);
        ArgumentException.ThrowIfNullOrWhiteSpace(ticker);
        ct.ThrowIfCancellationRequested();
        throw new NotSupportedException(
            $"The corporate-action adjustment service must implement {nameof(PrepareAsync)} to enforce the requested " +
            "corporate-action effective-through boundary.");
    }

    /// <summary>
    /// Adjusts historical bars for stock splits and dividends using Security Master data.
    /// </summary>
    /// <param name="bars">Original historical bars (not modified).</param>
    /// <param name="ticker">Ticker symbol to resolve to security ID.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>New list of adjusted bars, or original bars if security not found or no actions recorded.</returns>
    Task<IReadOnlyList<HistoricalBar>> AdjustAsync(
        IReadOnlyList<HistoricalBar> bars,
        string ticker,
        CancellationToken ct = default);

    /// <summary>
    /// Adjusts a single historical bar without requiring the caller to buffer a replay window.
    /// </summary>
    /// <param name="bar">Original historical bar.</param>
    /// <param name="ticker">Ticker symbol to resolve to security ID.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Adjusted bar, or the original bar if security not found or no actions recorded.</returns>
    async Task<HistoricalBar> AdjustBarAsync(
        HistoricalBar bar,
        string ticker,
        CancellationToken ct = default)
    {
        var adjusted = await AdjustAsync([bar], ticker, ct).ConfigureAwait(false);
        return adjusted.Count == 0 ? bar : adjusted[0];
    }

    /// <summary>
    /// Adjusts historical bars as a stream, yielding adjusted bars incrementally.
    /// </summary>
    /// <param name="bars">Source historical bars stream.</param>
    /// <param name="ticker">Ticker symbol to resolve to security ID.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Adjusted bars stream.</returns>
    async IAsyncEnumerable<HistoricalBar> AdjustAsync(
        IAsyncEnumerable<HistoricalBar> bars,
        string ticker,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        var buffered = new List<HistoricalBar>();
        await foreach (var bar in bars.WithCancellation(ct).ConfigureAwait(false))
        {
            buffered.Add(bar);
        }

        var adjusted = await AdjustAsync(buffered, ticker, ct).ConfigureAwait(false);
        foreach (var bar in adjusted)
        {
            yield return bar;
        }
    }
}
