using Meridian.Contracts.ReferenceRates;

namespace Meridian.Backtesting.Sdk.Strategies.Composed;

public sealed partial class ComposedStrategy
{
    private void ValidateEconomicDatasets()
    {
        foreach (var series in _compiled.Series)
        {
            if (series.EconomicInput is not { } binding)
                continue;
            if (!_economicDatasets.TryGetValue(binding.ReceiptSha256, out var dataset)
                || dataset.Request.Mode is FredEconomicAcquisitionMode.LatestAvailable or FredEconomicAcquisitionMode.InitialRelease
                || dataset.Slices is not { Count: > 0 }
                || dataset.Slices.Any(slice => !string.Equals(slice.NativeUnits, binding.NativeUnits, StringComparison.Ordinal)))
                throw new StrategyDefinitionException($"Economic series '{series.Name}' requires a compatible, retained point-in-time dataset. No latest or other-unit values were substituted.");
        }
    }

    private double? EvaluateEconomicInput(FredEconomicSeriesBinding binding)
    {
        // Daily bars carry a session date, not an exact decision timestamp. Admit
        // only information already eligible at the beginning of that UTC day.
        var decision = new DateTimeOffset(_context.Date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
        var evidence = FredEconomicInformationAdmission.AtDecision(_economicDatasets[binding.ReceiptSha256],
            decision, binding.MaxObservationAgeDays);
        return evidence.Status == FredEconomicAdmissionStatus.Available
            && evidence.Observation?.Value is { } value ? (double)value : null;
    }
}
