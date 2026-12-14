using Meridian.Contracts.EconomicScenarios;

namespace Meridian.Application.EconomicScenarios;

public sealed record InvestigationQueue(
    EconomicComparison[] Mandatory, EconomicComparison[] Blocked, EconomicComparison[] Optional,
    string[] Percentage, string[] Valuation, string[] Threshold, string[] Decision)
{
    public static InvestigationQueue Rank(IEnumerable<EconomicCase> cases, int budget)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(budget);
        var rows = cases.Select(EconomicReplay.Compare).OrderBy(x => x.Known.Id, StringComparer.Ordinal).ToArray();
        if (rows.Select(x => x.Known.Id).Distinct().Count() != rows.Length ||
            rows.Select(x => (x.Known.Scope, x.Known.Cutoff)).Distinct().Count() != 1)
            throw new ArgumentException("Expected unique cases in one scope at one cutoff.", nameof(cases));

        var mandatory = rows.Where(x => x.Known.Mandatory).ToArray();
        var reserved = mandatory.Select(x => x.Known.DecisionId).ToHashSet(StringComparer.Ordinal);
        var eligible = rows.Where(x => x.Blocker == null && !reserved.Contains(x.Known.DecisionId)).ToArray();
        static decimal Impact(EconomicComparison x) => Math.Abs(x.First!.Exposure - x.Second!.Exposure);
        static decimal Distance(EconomicComparison x) =>
            Math.Min(Math.Abs(Math.Max(0, x.First!.RawDelivery) - x.Known.MinimumTransfer),
                Math.Abs(Math.Max(0, x.Second!.RawDelivery) - x.Known.MinimumTransfer));

        string[] Pick(IEnumerable<EconomicComparison> ranked) =>
            ranked.DistinctBy(x => x.Known.DecisionId).Take(budget).Select(x => x.Known.Id).ToArray();

        return new(mandatory, rows.Where(x => x.Blocker != null).ToArray(),
            eligible,
            Pick(eligible.OrderByDescending(x => Impact(x) / Math.Max(x.First!.Exposure, x.Second!.Exposure))),
            Pick(eligible.OrderByDescending(Impact)),
            Pick(eligible.OrderByDescending(x => x.TransferChanged).ThenBy(Distance).ThenBy(x => x.Known.Deadline).ThenByDescending(Impact)),
            Pick(eligible.OrderByDescending(x => x.TransferChanged || x.FundingChanged)
                .ThenBy(x => x.Known.Deadline).ThenByDescending(x => x.FundingChanged && x.TransferChanged)
                .ThenByDescending(Impact)));
    }

    // Labels are supplied only after ranking. Never infer validation success from predicted flips.
    public CaptureScore Score(IReadOnlyDictionary<string, string[]> labels)
    {
        if (Optional.Any(x => !labels.ContainsKey(x.Known.Id)))
            throw new ArgumentException("Missing evaluation label.", nameof(labels));
        int Count(string[] ids) => ids.SelectMany(id => labels[id]).Distinct().Count();
        return new(Count(Percentage), Count(Valuation), Count(Threshold), Count(Decision));
    }
}

public sealed record CaptureScore(int Percentage, int Valuation, int Threshold, int Decision)
{
    public int StrongestBaseline => Math.Max(Threshold, Math.Max(Percentage, Valuation));
    public decimal? RelativeLift => StrongestBaseline == 0 ? null : (decimal)Decision / StrongestBaseline - 1;
}
