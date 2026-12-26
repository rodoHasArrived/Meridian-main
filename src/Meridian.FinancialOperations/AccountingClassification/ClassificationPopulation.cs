using Meridian.FinancialOperations.Reconciliation;
using Meridian.Storage.Ledger;

namespace Meridian.FinancialOperations.AccountingClassification;

public sealed record ClassificationPopulation(
    ClassificationHistory History,
    LedgerBookRecord Book,
    LedgerAccountingPeriod Period,
    IReadOnlyList<AcceptedFinancialTransaction> Transactions,
    int UnenrolledFiles,
    bool IncludesLegacy,
    IReadOnlyList<string> CoverageIssues,
    Guid? OrganizationId = null)
{
    public ClassificationSubject Subject => History.Subject;
    internal bool Open => Period.Status == "Open";

    internal TransactionClassifier Classifier => new(History, Period.PeriodId, Book.BaseCurrency, Book.AccountingPolicyId);

    internal AcceptedFinancialTransaction Current(string economicId, string revisionId)
    {
        var source = Transactions.SingleOrDefault(s => s.EconomicId == economicId && s.RevisionId == revisionId)
            ?? throw new InvalidOperationException("The selected financial event changed or left this population. Refresh and review it.");
        return source;
    }
}

public interface IClassificationPopulationSource
{
    Task<ClassificationPopulation> LoadAsync(ClassificationSubject subject, Guid periodId, CancellationToken ct);
}
