namespace Meridian.Backtesting.Sdk;

/// <summary>Frozen predictor and chronological split. TrainingThrough includes the last training label.</summary>
public sealed record ConformalSplit(string ModelVersion, DateTimeOffset TrainingThrough,
    DateTimeOffset TestFrom, decimal Coverage = 0.90m, int MinimumSamples = 30);

/// <summary>Point and scale are in the same units. AvailableAt includes publication delay.</summary>
public sealed record ScaledForecast(string ModelVersion, DateTimeOffset AvailableAt, decimal Point, decimal Scale);

public sealed record CalibrationObservation(ScaledForecast Forecast, DateTimeOffset OutcomeAvailableAt, decimal Actual);

public sealed record PredictionInterval(decimal Lower, decimal Upper, decimal HalfWidth)
{
    public bool Contains(decimal actual) => actual >= Lower && actual <= Upper;
}

public enum ForecastGateReason
{
    Accepted, Missing, WrongModel, Future, Stale, InvalidScale, InsufficientCalibration, TooWide, UnrepresentableInterval
}

public sealed record ForecastGate(ForecastGateReason Reason, PredictionInterval? Interval)
{
    public bool Accepted => Reason == ForecastGateReason.Accepted;
    public bool HasUsablePoint => Reason is ForecastGateReason.Accepted or ForecastGateReason.TooWide
        or ForecastGateReason.InsufficientCalibration or ForecastGateReason.InvalidScale
        or ForecastGateReason.UnrepresentableInterval;
}

/// <summary>
/// Frozen split-conformal calibration. The caller trains the predictor before the split and supplies
/// out-of-training predictions. Nominal marginal coverage assumes exchangeable normalized errors.
/// </summary>
public sealed class ConformalCalibration
{
    public string MethodVersion => "absolute-scaled-split/1";
    public ConformalSplit Split { get; }
    public int Samples { get; }
    public long Rank { get; }
    private readonly ConformalScore? _score;

    /// <summary>Display value, null for insufficient evidence or a ratio outside decimal range.
    /// Evaluate scales the exact ratio before conversion, independently of this value.</summary>
    public decimal? Quantile { get; }

    private ConformalCalibration(ConformalSplit split, ConformalScore[] scores)
    {
        Split = split;
        Samples = scores.Length;
        Rank = ConformalScore.Rank(Samples, split.Coverage);
        // A rank of n+1 calls for an unbounded interval. Never clamp it to the sample maximum.
        if (Samples >= split.MinimumSamples && Rank <= Samples)
        {
            Array.Sort(scores);
            _score = scores[Rank - 1];
            Quantile = _score.Value.Width(1m);
        }
    }

    public static ConformalCalibration Fit(ConformalSplit split, IReadOnlyList<CalibrationObservation> observations)
    {
        ArgumentNullException.ThrowIfNull(split);
        ArgumentNullException.ThrowIfNull(observations);
        ArgumentException.ThrowIfNullOrWhiteSpace(split.ModelVersion);
        if (split.TrainingThrough >= split.TestFrom || split.Coverage is <= 0 or >= 1 || split.MinimumSamples < 1)
            throw new ArgumentOutOfRangeException(nameof(split));

        var scores = new ConformalScore[observations.Count];
        var previous = split.TrainingThrough;
        for (var i = 0; i < scores.Length; i++)
        {
            var row = observations[i];
            if (row?.Forecast is not { } f || f.ModelVersion != split.ModelVersion || f.Scale <= 0
                || f.AvailableAt <= previous || f.AvailableAt >= row.OutcomeAvailableAt
                || row.OutcomeAvailableAt >= split.TestFrom)
                throw new ArgumentException("Require ordered, same-model forecasts after training with labels before testing.",
                    nameof(observations));
            scores[i] = ConformalScore.From(row);
            previous = f.AvailableAt;
        }
        return new(split, scores);
    }

    /// <summary>Use the baseline on any refusal. Keep wide intervals for unbiased coverage measurement.</summary>
    public ForecastGate Evaluate(ScaledForecast? forecast, DateTimeOffset decision, TimeSpan maximumAge,
        decimal maximumHalfWidth)
    {
        if (decision < Split.TestFrom || maximumAge < TimeSpan.Zero || maximumHalfWidth < 0)
            throw new ArgumentOutOfRangeException(nameof(decision), "Require held-out time and nonnegative limits.");
        if (forecast is null)
            return new(ForecastGateReason.Missing, null);
        if (forecast.ModelVersion != Split.ModelVersion)
            return new(ForecastGateReason.WrongModel, null);
        if (forecast.AvailableAt > decision)
            return new(ForecastGateReason.Future, null);
        if (forecast.AvailableAt < Split.TestFrom || decision - forecast.AvailableAt > maximumAge)
            return new(ForecastGateReason.Stale, null);
        if (forecast.Scale <= 0)
            return new(ForecastGateReason.InvalidScale, null);
        if (_score is not { } score)
            return new(ForecastGateReason.InsufficientCalibration, null);
        if (score.Width(forecast.Scale) is not { } width || !ConformalScore.BoundsFit(forecast.Point, width))
            return new(ForecastGateReason.UnrepresentableInterval, null);
        return new(width <= maximumHalfWidth ? ForecastGateReason.Accepted : ForecastGateReason.TooWide,
            new(forecast.Point - width, forecast.Point + width, width));
    }
}
