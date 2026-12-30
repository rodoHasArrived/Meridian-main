using Meridian.DataIntegration.Reconciliation;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.FinancialOperations.Reconciliation;

namespace Meridian.FinancialOperations.AccountingClassification;

public sealed record StatementReturnWindow(DateOnly Start, DateOnly End, string RunId, string Currency,
    decimal? OpeningCash = null, decimal? ClosingCash = null);

public sealed record StatementReturnEvidence(
    IReadOnlyList<StatementReturnWindow> Windows,
    IReadOnlyList<ClassificationDecision> Decisions,
    IReadOnlyList<string> Issues);

public interface IStatementReturnEvidenceReader
{
    Task<StatementReturnEvidence> ReadAsync(string tenant, string company, Guid account, Guid entity,
        DateOnly from, DateOnly to, IReadOnlySet<string> acceptedBalances, CancellationToken ct);
}

/// <summary>Read through the same accepted selection and journal verification as close on every request.</summary>
public sealed class StatementReturnEvidenceReader(
    FinancialImportReader batches, ICanonicalStatementStore canonical, StatementHoldingEvidenceReader holdings,
    IClassificationPopulationSource populations, ClassificationProjectionService projector) : IStatementReturnEvidenceReader
{
    public async Task<StatementReturnEvidence> ReadAsync(string tenant, string company, Guid account, Guid entity,
        DateOnly from, DateOnly to, IReadOnlySet<string> acceptedBalances, CancellationToken ct)
    {
        var windows = new List<StatementReturnWindow>();
        var decisions = new List<ClassificationDecision>();
        var issues = new List<string>();
        var active = (await batches.ListAcceptedAsync(tenant, company, account, ct).ConfigureAwait(false))
            .Where(b => b.Subject.Start <= to && b.Subject.End > from).ToArray();
        var imports = (await canonical.ListImportsAsync(ct).ConfigureAwait(false))
            .Where(i => acceptedBalances.Contains(i.ImportId) && i.AccountingScope is not null &&
                Guid.TryParse(i.FundAccountId, out var id) && id == account &&
                i.StatementPeriodStart <= to && i.StatementPeriodEnd > from).ToArray();
        var subjects = active.Select(b => (Subject: ClassificationSubject.From(tenant, company, b.Subject.Scope),
                Period: Guid.Parse(b.Subject.Scope.PeriodId!)))
            .Concat(imports.Select(i => (Subject: new ClassificationSubject(tenant, company,
                i.AccountingScope!.FundProfileId, i.AccountingScope.LedgerBookId, account, entity),
                Period: i.AccountingScope.AccountingPeriodId))).Distinct();
        foreach (var (subject, period) in subjects)
        {
            if (subject.EntityId != entity || subject.FundAccountId != account)
                throw new UnauthorizedAccessException("Statement ownership changed.");
            var population = await populations.LoadAsync(subject, period, ct).ConfigureAwait(false);
            issues.AddRange(population.CoverageIssues);
            var ledger = await projector.ReadAsync(population, ct).ConfigureAwait(false);
            var disposition = ledger.For(population);
            var currency = population.Book.BaseCurrency;
            var reviews = population.History.Changes.Where(c => c.Review?.PeriodId == period)
                .ToLookup(c => c.Review!.Source.EconomicId);
            foreach (var batch in active.Where(b => b.Subject.Scope.LedgerBookId == subject.LedgerBookId &&
                Guid.Parse(b.Subject.Scope.PeriodId!) == period))
            {
                if (await batches.EvaluateAsync(batch.Subject.Scope, tenant, company, ct).ConfigureAwait(false)
                    is not { Status: "Ready" })
                    issues.Add($"Review the replacement and opening controls for batch {batch.BatchId}.");
                foreach (var control in batch.Assessment!.Controls.Where(c => c.Symbol is null))
                    windows.Add(new(batch.Subject.Start, batch.Subject.End, batch.Receipt!.RunId,
                        control.Currency, control.Opening, control.Closing));
            }

            // A holdings-only file cannot attest to an empty activity history. Standalone files
            // must also be enrolled, completed and present in the verified accounting population.
            foreach (var import in imports.Where(i => i.AccountingScope!.AccountingPeriodId == period &&
                i.AccountingScope.LedgerBookId == subject.LedgerBookId &&
                population.Transactions.Any(t => t.BatchId == Guid.Empty && t.RunId == i.ImportId)))
            {
                var retained = await holdings.ReadAsync(import.ImportId, ct).ConfigureAwait(false);
                if (retained?.Import != import || retained.IncompleteReason is not null)
                    issues.Add($"Reimport the complete statement {import.ImportId} and verify its revision.");
                else
                    windows.Add(new(import.StatementPeriodStart, import.StatementPeriodEnd, import.ImportId, currency));
            }

            foreach (var transaction in population.Transactions.Where(t => t.Record.TradeDate == default ||
                (t.Record.TradeDate > from && t.Record.TradeDate <= to)))
            {
                var decision = disposition.Evaluate(transaction);
                if (decision is { Status: ClassificationStatus.Posted, Treatment: StatementTreatment.InternalTransfer })
                {
                    var change = reviews[transaction.EconomicId].LastOrDefault();
                    if (change?.Review is
                        {
                            Action: ClassificationReviewAction.Adjudicate,
                            Treatment: StatementTreatment.InternalTransfer, CounterpartyAccountId: not null,
                            CounterpartyEconomicId: not null, CounterpartyRevisionId: not null
                        } review &&
                        TransactionClassifier.SameRevision(review.Source, transaction) &&
                        review.PolicyId == population.Book.AccountingPolicyId)
                        decision = decision with { Review = change };
                    else
                        issues.Add($"Reconfirm the transfer pairing for {transaction.EconomicId}.");
                }
                if (decision.Status == ClassificationStatus.Excluded &&
                    (decision.Review?.Review?.Action != ClassificationReviewAction.ApproveExclusion ||
                     TransactionClassifier.Reversal(transaction.Record.ActivityType) ||
                     TransactionClassifier.Reversal(transaction.Record.ProviderActivityCode ?? string.Empty) ||
                     TransactionClassifier.Reversal(transaction.Record.ActivitySubtype ?? string.Empty) ||
                     TransactionClassifier.Reversal(transaction.Record.Description ?? string.Empty)))
                    issues.Add($"Review the exclusion or reversal for {transaction.EconomicId}.");
                if (!windows.Any(w => w.RunId == transaction.RunId && w.Start <= transaction.Record.TradeDate &&
                    w.End >= transaction.Record.TradeDate) && decision is not
                    { Status: ClassificationStatus.Excluded, Review.Review: { Action: ClassificationReviewAction.ApproveExclusion, CounterpartyEconomicId: not null } })
                    issues.Add($"Verify active statement coverage for {transaction.EconomicId} on {transaction.Record.TradeDate:yyyy-MM-dd}.");
                if (disposition.Duplicates(transaction).Count > 0)
                    issues.Add($"Review duplicate activity for {transaction.EconomicId} before measuring returns.");
                decisions.Add(decision);
            }
        }
        return new(windows, decisions, issues);
    }
}
