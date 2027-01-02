namespace Meridian.Backtesting.Tests;

public sealed class ConformalCalibrationTests
{
    private static readonly DateTimeOffset Training = DateTimeOffset.UnixEpoch;
    private static readonly DateTimeOffset Test = Training.AddDays(10);
    private static readonly ConformalSplit Split = new("frozen-v1", Training, Test, 0.6m, 4);
    private static readonly TimeSpan Age = TimeSpan.FromMinutes(1);

    private static CalibrationObservation Observation(int day, decimal error) =>
        new(new(Split.ModelVersion, Training.AddDays(day), 10, 2), Training.AddDays(day).AddHours(1), 10 + error);

    private static CalibrationObservation[] Sample() =>
        [Observation(1, -8), Observation(2, 2), Observation(3, 6), Observation(4, -4)];

    [Fact]
    public void UsesFiniteSampleRankWithoutInterpolationAndIncludesBothEndpoints()
    {
        var sample = Sample();
        var fit = ConformalCalibration.Fit(Split, sample);
        Assert.Equal("absolute-scaled-split/1", fit.MethodVersion);
        Assert.Equal(4, fit.Samples);
        Assert.Equal(3, fit.Rank);
        Assert.Equal(3m, fit.Quantile);
        Assert.Equal(3m, ConformalCalibration.Fit(Split, Sample()).Quantile);
        sample[0] = Observation(1, 0);
        var forecast = new ScaledForecast("frozen-v1", Test, 4, 2);
        var gate = fit.Evaluate(forecast, Test + Age, Age, 5);
        Assert.Equal(ForecastGateReason.TooWide, gate.Reason);
        Assert.False(gate.Accepted);
        Assert.NotNull(gate.Interval);
        Assert.Equal(new PredictionInterval(-2, 10, 6), gate.Interval);
        Assert.True(gate.Interval.Contains(-2));
        Assert.True(gate.Interval.Contains(10));
        Assert.False(gate.Interval.Contains(10.01m));
        Assert.True(fit.Evaluate(forecast, Test + Age, Age, 6).Accepted);
        Assert.Equal(4, ConformalCalibration.Fit(Split with { Coverage = 0.61m }, Sample()).Rank);
    }

    [Fact]
    public void DoesNotSubstituteTheLargestErrorForAnUnattainableRankOrIgnoreTheMinimum()
    {
        foreach (var fit in new[]
        {
            ConformalCalibration.Fit(Split with { Coverage = 0.9m }, Sample()),
            ConformalCalibration.Fit(Split with { MinimumSamples = 5 }, Sample()),
            ConformalCalibration.Fit(Split, [])
        })
        {
            Assert.Null(fit.Quantile);
            var gate = fit.Evaluate(new("frozen-v1", Test, 3, 1), Test, Age, 100);
            Assert.Equal(ForecastGateReason.InsufficientCalibration, gate.Reason);
            Assert.Null(gate.Interval);
            Assert.False(gate.Accepted);
        }
    }

    [Fact]
    public void RejectsContaminatedSplitsMalformedSamplesAndInvalidLimits()
    {
        var row = Sample()[0];
        var f = row.Forecast;
        foreach (var invalid in new CalibrationObservation[][]
        {
            [row, row], [Sample()[1], row], [row with { OutcomeAvailableAt = Test }],
            [row with { OutcomeAvailableAt = f.AvailableAt }],
            [row with { Forecast = f with { AvailableAt = Training } }],
            [row with { Forecast = f with { Scale = 0 } }],
            [row with { Forecast = f with { ModelVersion = "other" } }]
        })
            Assert.Throws<ArgumentException>(() => ConformalCalibration.Fit(Split, invalid));
        foreach (var invalid in new[] { Split with { Coverage = 1 }, Split with { Coverage = 0 },
            Split with { TrainingThrough = Test }, Split with { MinimumSamples = 0 } })
            Assert.Throws<ArgumentOutOfRangeException>(() => ConformalCalibration.Fit(invalid, Sample()));
        var fit = ConformalCalibration.Fit(Split, Sample());
        Assert.Throws<ArgumentOutOfRangeException>(() => fit.Evaluate(null, Test - Age, Age, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => fit.Evaluate(null, Test, -Age, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => fit.Evaluate(null, Test, Age, -1));
    }

    [Fact]
    public void MissingStaleFutureAndMismatchedPredictionsCannotAuthorizeDeviation()
    {
        var fit = ConformalCalibration.Fit(Split, Sample());
        var forecast = new ScaledForecast("frozen-v1", Test, 2, 1);
        ForecastGateReason Reason(ScaledForecast? f) => fit.Evaluate(f, Test + Age + Age, Age, 10).Reason;
        Assert.Equal(ForecastGateReason.Missing, Reason(null));
        Assert.Equal(ForecastGateReason.Stale, Reason(forecast));
        Assert.Equal(ForecastGateReason.Future, Reason(forecast with { AvailableAt = Test.AddDays(1) }));
        Assert.Equal(ForecastGateReason.WrongModel, Reason(forecast with { ModelVersion = "v2" }));
        Assert.Equal(ForecastGateReason.InvalidScale, Reason(forecast with { AvailableAt = Test + Age, Scale = -1 }));
    }

    [Fact]
    public void RecurringScoresKeepEqualResidualsCoveredAndTinyWidthsCannotPassAZeroLimit()
    {
        var forecast = new ScaledForecast(Split.ModelVersion, Training.AddHours(1), 0m, 3m);
        var split = Split with { MinimumSamples = 1, Coverage = 0.5m };
        var fit = ConformalCalibration.Fit(split, [new(forecast, Training.AddDays(1), 1m)]);
        var gate = fit.Evaluate(forecast with { AvailableAt = Test }, Test, Age, 1m);
        Assert.True(gate.Accepted);
        Assert.Equal(new PredictionInterval(-1m, 1m, 1m), gate.Interval);
        var tiny = ConformalCalibration.Fit(split, [new(forecast, Training.AddDays(1), 1e-28m)]);
        var denied = tiny.Evaluate(forecast with { AvailableAt = Test, Scale = 1m }, Test, Age, 0m);
        Assert.Equal(ForecastGateReason.TooWide, denied.Reason);
        Assert.Equal(1e-28m, denied.Interval!.HalfWidth);
    }

    [Fact]
    public void IndependentScaledErrorsHaveNearNominalCoverageOnDisjointHeldOutData()
    {
        const int count = 10_000;
        var random = new Random(2435);
        CalibrationObservation Draw(DateTimeOffset at)
        {
            var point = random.Next(-30, 31);
            var scale = random.Next(1, 20);
            var error = 2m * (decimal)random.NextDouble() - 1m;
            return new(new(Split.ModelVersion, at, point, scale), at.AddSeconds(1), point + scale * error);
        }
        var split = Split with { Coverage = 0.9m };
        var fit = ConformalCalibration.Fit(split, Enumerable.Range(0, count)
            .Select(i => Draw(Test.AddMinutes(i - count))).ToArray());
        var covered = 0;
        for (var i = 0; i < count; i++)
        {
            var row = Draw(Test.AddMinutes(i));
            var interval = fit.Evaluate(row.Forecast, row.Forecast.AvailableAt, Age, 5).Interval!;
            if (interval.Contains(row.Actual))
                covered++;
        }
        // Independent uniform normalized errors. Allow >4 combined calibration and test standard errors.
        Assert.InRange((decimal)covered / count, 0.88m, 0.92m);
    }

    [Fact]
    public void OversizedDisplayQuantileStillProducesAFiniteScaledInterval()
    {
        var forecast = new ScaledForecast(Split.ModelVersion, Training.AddHours(1), 0m, 1e-28m);
        var split = Split with { MinimumSamples = 1, Coverage = 0.5m };
        var fit = ConformalCalibration.Fit(split, [new(forecast, Training.AddDays(1), 10m)]);
        Assert.Null(fit.Quantile);
        var gate = fit.Evaluate(forecast with { AvailableAt = Test }, Test, Age, 10m);
        Assert.True(gate.Accepted);
        Assert.Equal(new PredictionInterval(-10m, 10m, 10m), gate.Interval);
    }

    [Fact]
    public void UnrepresentableWidthOrEndpointRefusesDeviationAndMarksCoverageGap()
    {
        var split = Split with { MinimumSamples = 1, Coverage = 0.5m };
        var forecast = new ScaledForecast(Split.ModelVersion, Training.AddHours(1), 0m, 1m);
        var fit = ConformalCalibration.Fit(split, [new(forecast, Training.AddDays(1), 2m)]);
        foreach (var (point, scale) in new[] { (4m, decimal.MaxValue), (decimal.MaxValue, 1m),
            (decimal.MinValue, 1m), (decimal.MaxValue, 1e-28m) })
        {
            var gate = fit.Evaluate(new(Split.ModelVersion, Test, point, scale), Test, Age, 5m);
            Assert.False(gate.Accepted);
            Assert.True(gate.HasUsablePoint);
            Assert.Equal(ForecastGateReason.UnrepresentableInterval, gate.Reason);
            Assert.Null(gate.Interval);
        }
    }
}
