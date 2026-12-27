namespace Meridian.Contracts.SecurityMaster;

/// <summary>Version and interest evidence rules shared by replay, posting and correction review.</summary>
public static class SecurityCashFlowRowValidation
{
    public const int CurrentVersion = 2;

    public static bool IsSupported(StructuredCashFlowScheduleEntry row)
        => row.RowVersion switch
        {
            0 => row.InterestMeasuredFrom is null && row.InterestMeasuredTo is null && row.InterestSegments is null,
            1 => row.InterestSegments is null,
            CurrentVersion => TryValidateInterestSegments(row, out _),
            _ => false
        };

    public static bool TryValidateInterestSegments(StructuredCashFlowScheduleEntry row, out string? reason)
    {
        reason = null;
        if (row.InterestSegments is not { } segments)
            return true;
        if (segments.Count == 0)
        {
            if (row.InterestAmount == 0m)
                return true;
            reason = "Positive interest requires complete interest segment evidence.";
            return false;
        }
        if (row.InterestAccrualStart is not { } periodStart || row.InterestAccrualEnd is not { } periodEnd
            || periodEnd <= periodStart)
        {
            reason = "Interest segment evidence requires the original coupon interval.";
            return false;
        }
        var cursor = periodStart;
        var total = 0m;
        decimal? precedingFactorAfter = null;
        foreach (var segment in segments)
        {
            if (segment is null || segment.Start != cursor || segment.End <= segment.Start
                || segment.End > periodEnd || segment.PeriodStart != periodStart || segment.PeriodEnd != periodEnd
                || segment.ReferencePrincipal < 0m || segment.UnroundedInterestAmount < 0m
                || segment.Factor is < 0m or > 1m
                || segment.FactorAfter is not { } factorAfter || factorAfter < 0m || factorAfter > segment.Factor
                || precedingFactorAfter is { } preceding && segment.Factor != preceding
                || (segment.ReferencePrincipal == 0m) != (segment.Factor == 0m)
                || segment.ReferencePrincipal == 0m && segment.UnroundedInterestAmount != 0m)
            {
                reason = "Interest segments require contiguous original-period coverage, nonnegative economics and consistent opening/closing factors; zero principal and factor must occur together without interest.";
                return false;
            }
            try
            {
                total = checked(total + segment.UnroundedInterestAmount);
            }
            catch (OverflowException)
            {
                reason = "Interest segment totals exceed the supported monetary range.";
                return false;
            }
            cursor = segment.End;
            precedingFactorAfter = factorAfter;
        }
        if (cursor != periodEnd || decimal.Round(total, 4, MidpointRounding.AwayFromZero) != row.InterestAmount)
        {
            reason = "Interest segments must cover the whole coupon and reconcile to its rounded interest.";
            return false;
        }
        return true;
    }
}
