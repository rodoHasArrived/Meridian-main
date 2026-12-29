using System.Text.Json;
using Meridian.Application.DirectLending;
using Meridian.Contracts.DirectLending;
using Microsoft.Extensions.DependencyInjection;
using static Meridian.Ui.Shared.Services.InvestmentReview.Review;

namespace Meridian.Ui.Shared.Services.InvestmentReview;

public sealed partial class MeridianReviewSource
{
    private async Task<OwnerRead> LoanAsync(ReviewGrant grant, DateOnly date, DateTimeOffset cutoff, CancellationToken ct)
    {
        var loanId = Guid.Parse(grant.OwnerId);
        Require(loanId != Guid.Empty);
        var service = services.GetRequiredService<IDirectLendingService>();
        // Rebuild privately. A projection accessor can populate missing persisted aggregates.
        var history = (await service.GetHistoryAsync(loanId, ct).ConfigureAwait(false))
            .Where(x => x.RecordedAt <= cutoff && !(x.EffectiveDate > date)).Distinct()
            .OrderBy(x => x.AggregateVersion).ToArray();
        Require(history.Length is > 0 and <= 10000 && history.Select(x => x.EventId).Distinct().Count() == history.Length &&
            history.Select((e, index) => e.AggregateVersion == index + 1).All(x => x));
        var state = new DirectLendingEventRebuilder().Rebuild(loanId, history) ?? throw new InvalidDataException();
        var terms = state.Contract.CurrentTerms;
        var balances = state.Servicing.Balances;
        Require(state.LoanId == loanId && state.Contract.EffectiveDate <= date &&
            terms.BaseCurrency.ToString() == grant.Scope.Currency);
        var transactions = (await service.GetCashTransactionsAsync(loanId, ct).ConfigureAwait(false))
            .Where(x => x.RecordedAt <= cutoff && x.EffectiveDate <= date && x.SettlementDate <= date)
            .Distinct().OrderBy(x => x.CashTransactionId).ToArray();
        // IsVoided is current state, with no as-known void timestamp. Never infer historical
        // cash from that flag. The independently rebuilt principal remains available.
        var ambiguousCash = transactions.Any(x => x.IsVoided);
        transactions = transactions.Where(x => !x.IsVoided).ToArray();
        var ids = transactions.Select(x => x.CashTransactionId).ToHashSet();
        var allocations = (await service.GetPaymentAllocationsAsync(loanId, ct).ConfigureAwait(false))
            .Where(x => x.CreatedAt <= cutoff && ids.Contains(x.CashTransactionId))
            .Distinct().OrderBy(x => x.AllocationId).ToArray();
        Require(transactions.Length <= 10000 && allocations.Length <= 10000 && ids.Count == transactions.Length &&
            allocations.Select(x => x.AllocationId).Distinct().Count() == allocations.Length &&
            transactions.All(x => x.LoanId == loanId && x.Currency == terms.BaseCurrency) &&
            allocations.All(x => x.LoanId == loanId));
        var byPayment = allocations.ToLookup(x => x.CashTransactionId);
        var id = loanId.ToString("D");
        var report = new Review();
        report.Add("Serviced principal", balances.PrincipalOutstanding, source: id);
        report.Add("Accrued unpaid interest", balances.InterestAccruedUnpaid, source: id);
        report.Add("Unapplied cash", balances.UnappliedCash, source: id);
        foreach (var cash in transactions.Where(x => !x.IsVoided && x.TransactionType == "MixedPayment"))
            report.Add("Servicer payment", cash.Amount, source: cash.CashTransactionId.ToString("D"));
        if (ambiguousCash)
            report.State("Payment history", "Void timing unavailable", id);
        var collateral = (state.Servicing.Collateral ?? []).Where(x => x.AppraisalDate <= date).ToArray();
        var evidence = JsonSerializer.SerializeToElement(new
        {
            loanId,
            state.AggregateVersion,
            state.Contract.CurrentTermsVersion,
            terms.MaturityDate,
            terms.FixedAnnualRate,
            balances.PrincipalOutstanding,
            balances.UnappliedCash,
            Events = history.Select(x => new { x.EventId, x.AggregateVersion, x.RecordedAt, x.EffectiveDate }),
            Cash = transactions.Select(x => new { x.CashTransactionId, x.SourceEventId, x.Amount, x.SettlementDate, x.IsVoided }),
            Allocations = allocations.Select(x => new { x.AllocationId, x.CashTransactionId, x.TargetType, x.AllocatedAmount }),
            Property = collateral.Select(x => new { x.CollateralId, x.EstimatedValue, x.AppraisalDate })
        });
        var known = history.Select(x => x.RecordedAt).Concat(transactions.Select(x => x.RecordedAt))
            .Concat(allocations.Select(x => x.CreatedAt)).Max();
        return new(id, history.Length, known, evidence, report, facts =>
        {
            Require(!ambiguousCash && state.Servicing.Collateral?.Count == 1);
            var loan = facts.Deserialize<Mortgage>(Json)!;
            var property = collateral.Single();
            Require(property.CollateralType == CollateralType.RealEstate && property.Currency == terms.BaseCurrency &&
                property.CollateralId.ToString("D") == loan.Property && property.AppraisalDate <= date &&
                terms.RateTypeKind == RateTypeKind.Fixed && terms.PaymentFrequency == PaymentFrequency.Monthly &&
                terms.FixedAnnualRate == loan.Nominal && terms.InterestOnlyMonths == loan.InterestOnly &&
                terms.MaturityDate == loan.FirstDue.AddMonths(loan.Maturity - 1) &&
                state.Servicing.DrawdownLots.Single().OriginalPrincipal == loan.Original &&
                loan.Receipts.Length == transactions.Length && !state.Servicing.IsPikToggled);
            var receipts = loan.Receipts.ToDictionary(x => x.Id);
            var payments = history.Where(x => x.EventType == "loan.mixed-payment-applied").Select(x => x.EventId).ToHashSet();
            Require(payments.SetEquals(transactions.Select(x => x.SourceEventId)));
            foreach (var tx in transactions)
            {
                var receipt = receipts[tx.CashTransactionId.ToString("D")];
                var rows = byPayment[tx.CashTransactionId];
                Require(!tx.IsVoided && tx.TransactionType == "MixedPayment" && tx.Amount == receipt.Cash &&
                    tx.SettlementDate == receipt.Day && rows.All(x => x.SourceEventId == tx.SourceEventId &&
                        x.TargetType is "Interest" or "Principal" or "CommitmentFee" or "Fees" or "Penalty" or "Escrow") &&
                    rows.Where(x => x.TargetType == "Principal").Sum(x => x.AllocatedAmount) == receipt.Principal &&
                    rows.Where(x => x.TargetType == "Interest").Sum(x => x.AllocatedAmount) == receipt.Interest &&
                    rows.Where(x => x.TargetType == "Escrow").Sum(x => x.AllocatedAmount) == receipt.Escrow &&
                    rows.Where(x => x.TargetType is "Fees" or "Penalty" or "CommitmentFee").Sum(x => x.AllocatedAmount) == receipt.Fee);
            }
            Require(loan.Original - loan.Receipts.Sum(x => x.Principal) == balances.PrincipalOutstanding);
            return JsonSerializer.SerializeToElement(loan with
            {
                Accrued = balances.InterestAccruedUnpaid,
                Appraisal = property.EstimatedValue,
                Valued = property.AppraisalDate,
                PenaltyRate = terms.PrepaymentAllowed ? terms.PrepaymentPenaltyRate : null
            });
        });
    }
}
