using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;

namespace Meridian.Strategies.Services;

public sealed partial class SecurityMasterAccountingEventService
{
    // Generate one auditable preview per constant-face interval. Validate every interval
    // first so an unsupported day count never leaves a partially accrued position.
    private static void GenerateHeldAccruals(
        SecurityMasterAccountingEventRequest request, SecurityMasterAccountingSecurity security,
        SecurityMasterAccountingPosition position, List<ExpectedAccountingEventDto> events,
        List<AccrualCalculationResultDto> accruals, List<ExpectedJournalPreviewDto> previews,
        List<SecurityMasterAccountingIssueDto> issues, IReadOnlyList<StrategyFaceChange> changes,
        DateOnly start, DateOnly end, DayCountPeriodContext context, decimal annualRate)
    {
        if (end <= start)
            return;
        var periods = new List<(DateOnly Start, DateOnly End, decimal Face, decimal Fraction)>();
        void Refuse(string reason) => issues.Add(CreateIssue("SM_ACCRUAL_HOLDING_PERIOD_UNAVAILABLE",
            "security-master", security.Symbol, position.AccountId, reason, ReconciliationBreakSeverity.High));
        if (changes.Count == 0 || changes.Any(static change => change.EffectiveDate == default)
            || changes.Sum(static change => change.FaceChange) != position.ParAmount)
        {
            Refuse("Dated face amounts must reconcile to the held position before interest can be accrued.");
            return;
        }
        if (!DayCountConventions.TryParseTerm(security.FixedIncomeTerms!.DayCountConvention, out var convention))
        {
            Refuse("The holding period requires a supported contractual day count.");
            return;
        }
        var face = 0m;
        var cursor = start;
        foreach (var group in changes.GroupBy(static change => change.EffectiveDate).OrderBy(static group => group.Key))
        {
            var boundary = Min(end, group.Key);
            if (!AccumulateTo(boundary))
                return;
            face += group.Sum(static change => change.FaceChange);
            if (face < 0m)
            {
                Refuse("The reported reductions exceed the face held on that date.");
                return;
            }
        }
        if (!AccumulateTo(end))
            return;

        foreach (var period in periods)
        {
            // The actual dates and face enter the retained input hash and the event identity.
            GenerateAccrual(request with { PeriodStart = period.Start, PeriodEnd = period.End },
                security, position with { ParAmount = period.Face }, events, accruals, previews, period.Start,
                period.End, convention, annualRate, period.Fraction);
        }

        bool AccumulateTo(DateOnly boundary)
        {
            if (boundary <= cursor)
                return true;
            if (face > 0m)
            {
                if (!DayCountConventions.TryFraction(convention, cursor, boundary, context, out var fraction, out var reason))
                {
                    Refuse(reason ?? "The contractual day count could not be applied to the holding period.");
                    return false;
                }
                periods.Add((cursor, boundary, face, fraction));
            }
            cursor = boundary;
            return true;
        }
    }
}
