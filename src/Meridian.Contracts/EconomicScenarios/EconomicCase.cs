namespace Meridian.Contracts.EconomicScenarios;

/// <summary>Percent-of-par liability mark. Neither candidate is an authoritative price selection.</summary>
public sealed record CandidateMark(string Source, decimal Price, DateTimeOffset EffectiveAt, DateTimeOffset RecordedAt);

/// <summary>Frozen USD, single-contract, cash-only netting set. Opening cash excludes already posted collateral.</summary>
public sealed record EconomicCase(
    string Id, string Scope, string Account, string NettingSet, string Security, string TermsVersion,
    string DecisionId, DateTimeOffset Cutoff, DateTimeOffset Deadline, bool Mandatory,
    CandidateMark First, CandidateMark Second, decimal Face, decimal Threshold,
    decimal MinimumTransfer, decimal Rounding, decimal Posted, decimal? AvailableCash,
    decimal Reserve, decimal? AnnualRate, int FundingDays, string? CoverageBlocker);

public sealed record MarkProjection(
    string Source, decimal Exposure, decimal RawDelivery, decimal Delivery,
    decimal CashAfterDelivery, decimal FundingGap, decimal? EstimatedInterest);

public sealed record EconomicComparison(
    string Version, string Digest, EconomicCase Known, MarkProjection? First, MarkProjection? Second,
    string? Blocker)
{
    public bool FundingChanged => First is not null && Second is not null &&
        (First.FundingGap > 0) != (Second.FundingGap > 0);

    public bool TransferChanged => First is not null && Second is not null &&
        (First.Delivery > 0) != (Second.Delivery > 0);

    public decimal? CashDelta => Second?.CashAfterDelivery - First?.CashAfterDelivery;
}

public sealed record SettlementEvidence(string Scope, string Digest, string SelectedSource,
    DateTimeOffset ChosenAt, DateTimeOffset SettledAt, string Transaction, decimal InterestPaid);
