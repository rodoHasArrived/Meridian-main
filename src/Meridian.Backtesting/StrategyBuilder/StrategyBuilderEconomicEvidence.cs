using System.Globalization;
using System.Text;
using Meridian.Backtesting.Sdk.Strategies.Composed;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.ReferenceRates;

namespace Meridian.Backtesting.StrategyBuilder;

/// <summary>Receipt provenance and a digest of the daily values admitted by a backtest.</summary>
public sealed record StrategyBuilderEconomicInputEvidence(
    string SeriesName, string ReceiptSha256, string NativeUnits, int MaxObservationAgeDays,
    FredEconomicConnectorBinding Connector, string AdmissionPolicy,
    int TradingDays, int UnavailableDays, DateOnly? LastTradingDay, string AdmissionSha256);

/// <summary>Absent economic evidence is not a zero, rankable result, or quiet signal.</summary>
public static class StrategyBuilderEconomicEvidence
{
    public static IReadOnlyList<StrategyBuilderEconomicInputEvidence> Capture(
        StrategyDefinition definition, IReadOnlyDictionary<string, RetainedFredEconomicDataset> receipts,
        IReadOnlyList<ComposedStrategyObservation> journal)
    {
        var results = new List<StrategyBuilderEconomicInputEvidence>();
        foreach (var series in definition.Series.Where(series => series.EconomicInput is not null))
        {
            var binding = series.EconomicInput!;
            var retained = receipts[binding.ReceiptSha256];
            var canonical = new StringBuilder();
            canonical.Append(CultureInfo.InvariantCulture,
                $"fred-admitted-series-v1|{binding.ReceiptSha256}|{binding.MaxObservationAgeDays}|{FredEconomicInformationAdmission.PolicyId}\n");
            var missing = 0;
            foreach (var day in journal)
            {
                var value = day.Series[series.Name];
                if (value is null)
                    missing++;
                canonical.Append(CultureInfo.InvariantCulture,
                    $"{day.Date:yyyy-MM-dd}|{(value is { } observed ? observed.ToString(CultureInfo.InvariantCulture) : "unavailable")}\n");
            }
            results.Add(new(series.Name, binding.ReceiptSha256, binding.NativeUnits, binding.MaxObservationAgeDays,
                retained.Receipt.Connector!, FredEconomicInformationAdmission.PolicyId, journal.Count, missing,
                journal.Count == 0 ? null : journal[^1].Date, Sha256Digest.ComputeUtf8(canonical.ToString())));
        }
        return results;
    }

    public static string? QualificationGap(StrategyDefinition definition, IReadOnlyList<StrategyBuilderEconomicInputEvidence>? evidence)
    {
        var bindings = definition.Series.Where(series => series.EconomicInput is not null).ToArray();
        if (bindings.Length == 0)
            return null;
        if (evidence is null || evidence.Count != bindings.Length)
            return "Economic inputs lack complete receipt-bound admission evidence.";
        foreach (var series in bindings)
        {
            var binding = series.EconomicInput!;
            var matches = evidence.Where(item => item.SeriesName == series.Name).ToArray();
            if (matches.Length != 1)
                return $"Economic input {series.Name} lacks unique admission evidence.";
            var item = matches[0];
            if (item.ReceiptSha256 != binding.ReceiptSha256 || item.NativeUnits != binding.NativeUnits
                || item.MaxObservationAgeDays != binding.MaxObservationAgeDays
                || item.Connector is not { IsCanonical: true }
                || item.AdmissionPolicy != FredEconomicInformationAdmission.PolicyId
                || !IsDigest(item.AdmissionSha256) || !IsDigest(item.ReceiptSha256)
                || item.TradingDays <= 0 || item.UnavailableDays != 0 || item.LastTradingDay is null)
                return $"Economic input {series.Name} is incomplete or does not match the pinned receipt and admission policy.";
        }
        return null;
    }

    private static bool IsDigest(string value) =>
        value is { Length: 64 } && value.All(char.IsAsciiHexDigitLower);
}
