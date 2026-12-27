using Meridian.FSharp.Ledger;

namespace Meridian.Strategies.Services;

/// <summary>Builds the existing F# kernel input without changing precision or missing-value flags.</summary>
public static class ReconciliationCheckInputs
{
    internal static IReadOnlyList<ReconciliationCheck> DescribeRetainedChecks(IEnumerable<PortfolioLedgerCheckDto> inputs)
        => inputs.Select(static check => new ReconciliationCheck(check,
            ReconciliationCheckMetadata.ForRetainedId(check.CheckId))).ToArray();

    public static PortfolioLedgerCheckDto CreateAmountCheck(
        string checkId,
        string label,
        decimal expectedAmount,
        decimal actualAmount,
        DateTimeOffset? expectedAsOf,
        DateTimeOffset? actualAsOf,
        string expectedSource = "portfolio",
        string actualSource = "ledger") =>
        new()
        {
            CheckId = checkId,
            Label = label,
            ExpectedSource = expectedSource,
            ActualSource = actualSource,
            ExpectedAmount = expectedAmount,
            ActualAmount = actualAmount,
            HasExpectedAmount = true,
            HasActualAmount = true,
            ExpectedPresent = true,
            ActualPresent = true,
            ExpectedAsOf = expectedAsOf ?? default,
            ActualAsOf = actualAsOf ?? default,
            HasExpectedAsOf = expectedAsOf.HasValue,
            HasActualAsOf = actualAsOf.HasValue,
            CategoryHint = "amount",
            MissingSourceHint = string.Empty,
            ActualKind = "amount"
        };

    public static PortfolioLedgerCheckDto CreateCoverageCheck(
        string checkId,
        string label,
        bool expectedPresent,
        bool actualPresent,
        DateTimeOffset? expectedAsOf,
        DateTimeOffset? actualAsOf,
        string categoryHint,
        string missingSourceHint,
        string actualKind,
        string expectedSource = "portfolio",
        string actualSource = "ledger") =>
        new()
        {
            CheckId = checkId,
            Label = label,
            ExpectedSource = expectedSource,
            ActualSource = actualSource,
            ExpectedAmount = 0m,
            ActualAmount = 0m,
            HasExpectedAmount = false,
            HasActualAmount = false,
            ExpectedPresent = expectedPresent,
            ActualPresent = actualPresent,
            ExpectedAsOf = expectedAsOf ?? default,
            ActualAsOf = actualAsOf ?? default,
            HasExpectedAsOf = expectedAsOf.HasValue,
            HasActualAsOf = actualAsOf.HasValue,
            CategoryHint = categoryHint,
            MissingSourceHint = missingSourceHint,
            ActualKind = actualKind
        };
}
