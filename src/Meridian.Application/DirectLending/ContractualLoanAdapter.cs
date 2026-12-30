using System.Text.Json;
using Meridian.Contracts.DirectLending;
using Meridian.FSharp.DirectLending.Aggregates;

namespace Meridian.Application.DirectLending;

internal static class ContractualLoanAdapter
{
    public const string Engine = "dl-engine-v2";

    // Keep the version in the terms hash. A deployment label alone must never upgrade an existing loan.
    public static string EngineFor(DirectLendingTermsDto terms, string legacy) =>
        terms.ProjectionVersion == 2 ? Engine : legacy == Engine ? "dl-engine-v1" : legacy;

    public static IReadOnlyList<ProjectedCashFlowDto> Project(
        DirectLendingTermsDto terms, LoanServicingStateDto state, ProjectionRunDto run)
    {
        var payments = ContractualLoan.Project(terms, state, run.ProjectionAsOf);
        var flows = new List<ProjectedCashFlowDto>();
        foreach (var row in payments)
        {
            var trace = JsonSerializer.Serialize(new
            {
                engine = Engine,
                dayCount = terms.DayCountBasis.ToString(),
                yearFraction = row.YearFraction,
                rateSource = terms.RateTypeKind == RateTypeKind.Fixed ? "fixed" : "flat-current-reset",
                resetDate = state.CurrentRateReset?.EffectiveDate,
                amortization = terms.AmortizationType.ToString()
            });
            if (row.Start < row.Due)
                flows.Add(new(Guid.NewGuid(), run.ProjectionRunId, run.LoanId, flows.Count + 1,
                    "Interest", row.Due, row.Start, row.Due, row.Interest, terms.BaseCurrency,
                    row.Basis, row.Rate, trace, run.GeneratedAt));
            if (row.Principal > 0)
                flows.Add(new(Guid.NewGuid(), run.ProjectionRunId, run.LoanId, flows.Count + 1,
                    "Principal", row.Due, null, null, row.Principal, terms.BaseCurrency,
                    row.Basis, null, trace, run.GeneratedAt));
        }
        return flows;
    }

    public static object AccrualPayload(Guid loanId, DailyAccrualEntryDto entry, decimal prepaidInterestConsumed)
    {
        if (entry.PeriodTotals is not null)
            return new
            {
                loanId,
                entry.AccrualEntryId,
                entry.AccrualDate,
                entry.InterestAmount,
                entry.CommitmentFeeAmount,
                entry.PenaltyAmount,
                entry.AnnualRateApplied,
                entry.PikInterestAmount,
                entry.PikCapitalizationDeferred,
                PrepaidInterestConsumed = prepaidInterestConsumed,
                entry.PeriodTotals
            };

        // Preserve the two historical event shapes, including property order.
        if (entry.PikCapitalizationDeferred)
            return new
            {
                loanId,
                entry.AccrualEntryId,
                entry.AccrualDate,
                entry.InterestAmount,
                entry.CommitmentFeeAmount,
                entry.PenaltyAmount,
                entry.AnnualRateApplied,
                entry.PikInterestAmount,
                entry.PikCapitalizationDeferred,
                PrepaidInterestConsumed = prepaidInterestConsumed
            };
        return new
        {
            loanId,
            entry.AccrualEntryId,
            entry.AccrualDate,
            entry.InterestAmount,
            entry.CommitmentFeeAmount,
            entry.PenaltyAmount,
            entry.AnnualRateApplied,
            entry.PikInterestAmount,
            PrepaidInterestConsumed = prepaidInterestConsumed
        };
    }
}
