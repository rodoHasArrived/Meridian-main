using Meridian.Contracts.Ledger;
using Meridian.FinancialOperations.AccountingClassification;

namespace Meridian.Ui.Shared.Services;

internal sealed class StatementJournalPreview(IAutomatedJournalDividendPositionResolver? positions = null,
    CorporateActionDividendEventProducer? dividends = null, DividendSettlementEventProducer? settlements = null)
    : IStatementJournalPreview
{
    public ManualJournalEntryDraftDto Preview(StatementDraftRequest request, IReadOnlyList<ChartOfAccountsNodeDto> chart) =>
        AutomatedJournalDraftIntakeService.PreviewPreparedDraft(request.ToPreparedDraft(), chart);

    public async Task<StatementDividendEvents> ResolveDividendAsync(ClassificationPopulation population,
        ClassificationDecision decision, string actor, DateTimeOffset at, Guid? validating, CancellationToken ct)
    {
        var s = population.Subject;
        var row = decision.Source.Record;
        var account = s.FundAccountId.ToString("D");
        var currency = population.Book.BaseCurrency;
        var date = row.TradeDate;
        AutomatedJournalEventProduction result;
        var declaration = decision.Treatment == StatementTreatment.DividendDeclaration;
        if (declaration)
        {
            if (positions is null || dividends is null)
                throw new InvalidOperationException("Dividend position or corporate-action authority is unavailable.");
            var run = decision.Review?.Review?.PositionRunId ?? decision.Source.RunId;
            var holding = await positions.ResolveAsync(new(
                decision.Source.EconomicId, AutomatedJournalScheduleKind.DividendCapture, s.FundProfileId, s.LedgerBookId,
                population.Period.PeriodId.ToString("D"), s.EntityId.ToString("D"), currency, date, date,
                date, TimeOnly.MinValue, "UTC", actor, TenantId: s.TenantId, CompanyId: s.CompanyId,
                PositionSnapshotScopes: [new(run, account)]), at, ct).ConfigureAwait(false);
            if (!holding.IsReady)
                throw new InvalidOperationException("Select a retained position run with verified holdings from before the ex-date.");
            var samples = holding.Positions.Where(p => string.Equals(p.Symbol, row.Symbol, StringComparison.OrdinalIgnoreCase)
                && p.FinancialAccountId == account).ToArray();
            result = await dividends.ProduceAsync(new(samples, currency, date, date, at), ct).ConfigureAwait(false);
            if (result.Events.Count == 0 && result.Skipped.Count > 0)
                throw new InvalidOperationException(string.Join(" ", result.Skipped.Select(static skipped => skipped.Reason).Distinct()));
        }
        else
        {
            if (settlements is null)
                throw new InvalidOperationException("Dividend settlement authority is unavailable.");
            result = await settlements.EvaluateAsync(new(s.FundProfileId, currency, date, date, at, s.LedgerBookId,
                s.EntityId.ToString("D"), s.TenantId, s.CompanyId), validating, ct).ConfigureAwait(false);
        }

        return new(result.Events, result.EvidenceAssessments);
    }
}

internal sealed class StatementDraftIntake(AutomatedJournalDraftIntakeService intake) : IStatementDraftIntake
{
    public async Task<StatementDraftReceipt> AdmitAsync(StatementDraftRequest request, CancellationToken ct)
    {
        var result = await intake.IntakeDraftsAsync(request.ToPreparedDraft(), ct).ConfigureAwait(false);
        return new(result.Created.SingleOrDefault(), result.Skipped.SingleOrDefault()?.Reason);
    }
}

internal static class StatementDraftMapping
{
    internal static AutomatedJournalPreparedDraftIntakeRequest ToPreparedDraft(this StatementDraftRequest request)
    {
        var s = request.Subject;
        return new(s.FundProfileId, request.Currency, [request.Draft], request.Actor, s.LedgerBookId,
            request.PeriodId.ToString("D"), s.EntityId.ToString("D"), s.TenantId, s.CompanyId,
            request.EvidenceAssessments, AccountingBasis: request.AccountingBasis);
    }
}
