using Meridian.Contracts.Workstation;

namespace Meridian.Wpf.ViewModels;

public sealed partial class FundLedgerViewModel
{
    private string _accountHeadlineEvidence = string.Empty;

    public string AccountHeadlineEvidence
    {
        get => _accountHeadlineEvidence;
        private set => SetProperty(ref _accountHeadlineEvidence, value);
    }

    private void ApplyCashSummary(CashFinancingSummary summary, FundAccountHeadlineDto? headline)
    {
        TotalCashText = summary.TotalCash.ToString("C2");
        GrossExposureText = summary.GrossExposure.ToString("C2");
        NetExposureText = summary.NetExposure.ToString("C2");
        TotalEquityText = headline?.Amount is decimal amount
            ? $"{amount:N2} {headline.Currency}"
            : "Unavailable";
        if (headline is { Amount: not null, Observations.Count: > 0 })
        {
            var earliest = headline.Observations.Min(static observation => observation.AsOfDate);
            var latest = headline.Observations.Max(static observation => observation.AsOfDate);
            AccountHeadlineEvidence = earliest == latest
                ? $"Retained account balances for {earliest:yyyy-MM-dd}."
                : $"Retained account balances dated {earliest:yyyy-MM-dd} through {latest:yyyy-MM-dd}.";
        }
        else
        {
            AccountHeadlineEvidence = headline?.UnavailableReason ?? "Account headline evidence is unavailable.";
        }
        if (headline?.Notes is { Count: > 0 } notes)
        {
            AccountHeadlineEvidence = $"{AccountHeadlineEvidence} {string.Join(" ", notes)}";
        }
        FinancingCostText = summary.FinancingCost?.ToString("C2") ?? "Unavailable";
        PendingSettlementText = summary.PendingSettlement.ToString("C2");
        CashFlowEntryCountText = summary.CashFlowEntryCount.ToString("N0");
        ProjectedInflowsText = summary.ProjectedInflows.ToString("C2");
        ProjectedOutflowsText = summary.ProjectedOutflows.ToString("C2");
        NetProjectedCashFlowText = summary.NetProjectedCashFlow.ToString("C2");
        ProjectionBucketSummaryText = summary.ProjectionBucketDays > 0
            ? $"{summary.CashFlowBuckets?.Count ?? 0} bucket(s) x {summary.ProjectionBucketDays}d"
            : "-";
        CashProjectionStatusText = summary.CashFlowEntryCount == 0
            ? "No run-derived cash-flow projections are available yet for the active fund."
            : $"{summary.CashFlowEntryCount} cash-flow event(s) are available across the shared fund continuity model.";

        CashFinancingHighlights.Clear();
        foreach (var highlight in summary.Highlights)
        {
            CashFinancingHighlights.Add(highlight);
        }

        CashFlowEntries.Clear();
        foreach (var entry in summary.CashFlowEntries ?? [])
        {
            CashFlowEntries.Add(entry);
        }

        CashFlowBuckets.Clear();
        foreach (var bucket in summary.CashFlowBuckets ?? [])
        {
            CashFlowBuckets.Add(bucket);
        }

        SelectedCashFlowEntry = CashFlowEntries.FirstOrDefault(entry => !string.IsNullOrWhiteSpace(entry.Symbol))
            ?? CashFlowEntries.FirstOrDefault();
    }
}
