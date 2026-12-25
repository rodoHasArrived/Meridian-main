using System.Globalization;

namespace Meridian.Contracts.Workstation;

/// <summary>
/// What a reconciliation break is, in one line: a title that tells it apart from its neighbours and
/// the difference in money when the source declared one. The browser's
/// <c>lib/reconciliation-break-headline.ts</c> follows the same rules.
/// </summary>
public static class ReconciliationBreakHeadline
{
    private const int MaxReasonLength = 120;

    /// <summary>Kind of break, then the recorded reason, for example "Cash difference: custodian balance is higher".</summary>
    public static string Title(ReconciliationBreakQueueItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        var kind = Describe(item.Category);
        var reason = string.Join(' ', (item.Reason ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (reason.Length == 0)
        {
            // Without a reason the case id is the only thing that separates two breaks of one kind.
            return $"{kind}: case {item.BreakId}";
        }

        if (reason.Length > MaxReasonLength)
        {
            var end = reason.LastIndexOf(' ', MaxReasonLength);
            reason = $"{reason[..(end > MaxReasonLength / 2 ? end : MaxReasonLength)].TrimEnd()}…";
        }

        return $"{kind}: {reason.TrimEnd('.')}";
    }

    /// <summary>
    /// The difference in value, or null when it is not known. It is known only when the source gave
    /// one complete money comparison in a declared currency; a bare number with no currency is not used.
    /// </summary>
    public static OperatorWorkItemAmountDto? KnownDifference(ReconciliationBreakQueueItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item.StatementEvidence is { } evidence)
        {
            // Positions, and trades with a quantity, also carry a units residual, so the money row is
            // the one the evidence names.
            return evidence.Match.Residuals.Where(row => row.Measure == evidence.Match.AmountMeasure).ToArray() is [var residual]
                && Currency(residual.Unit) is { } unit
                && decimal.TryParse(residual.Residual, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var amount)
                ? new OperatorWorkItemAmountDto(amount, unit)
                : null;
        }

        var values = (item.Measures ?? []).Where(static measure => measure.Kind == ReconciliationBreakMeasureKindDto.Value).ToArray();
        return values is [{ Expected: not null, Actual: not null, Variance: { } variance } value]
            && string.IsNullOrWhiteSpace(value.UnavailableReason)
            && Currency(value.Unit) is { } currency
                ? new OperatorWorkItemAmountDto(variance, currency)
                : null;
    }

    private static string? Currency(string? unit)
    {
        var code = unit?.Trim().ToUpper(CultureInfo.InvariantCulture);
        return code is { Length: 3 } && code.All(char.IsAsciiLetterUpper) ? code : null;
    }

    private static string Describe(ReconciliationBreakCategory category) => category switch
    {
        ReconciliationBreakCategory.CashMismatch => "Cash difference",
        ReconciliationBreakCategory.AmountMismatch => "Amount difference",
        ReconciliationBreakCategory.TimingMismatch => "Timing difference",
        ReconciliationBreakCategory.MissingLedgerCoverage => "Missing from the ledger",
        ReconciliationBreakCategory.MissingPortfolioCoverage => "Missing from the portfolio",
        ReconciliationBreakCategory.MissingBankCoverage => "Missing from the bank",
        ReconciliationBreakCategory.MissingCashCoverage => "Missing cash record",
        ReconciliationBreakCategory.MissingExternalStatementCoverage => "Missing from the statement",
        ReconciliationBreakCategory.ExternalStatementMismatch => "Statement difference",
        ReconciliationBreakCategory.ClassificationGap => "Not classified",
        ReconciliationBreakCategory.PartialMatch => "Partial match",
        _ => "Reconciliation difference"
    };
}
