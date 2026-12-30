using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Workstation;
using Meridian.DataIntegration.Reconciliation;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.Storage.Ledger;

namespace Meridian.FinancialOperations.AccountingClassification;

/// <summary>Pure read under the close or reporting-release fence. No recovery, intake or reconciliation lease.</summary>
public sealed class ClassificationCloseContributor(
    IClassificationPopulationSource? source, ILedgerJournalStore? ledger, IManualJournalEntryDraftStore? drafts,
    ICanonicalStatementStore? canonical, IAcceptedFinancialPopulationReader? batches, bool configured, TimeProvider clock)
    : IFinancialCloseContributor
{
    public string ContributorId => "classification";
    public string Owner => "Fund accounting";

    public async Task<FinancialCloseCheckDto?> EvaluateAsync(CloseReadinessScopeDto scope, string? tenantId,
        string? companyId, CancellationToken ct)
    {
        var at = clock.GetUtcNow();
        FinancialCloseCheckDto Unavailable() => new("Unavailable", at, [],
            "Statement accounting coverage or its durable journal evidence is unavailable.");
        try
        {
            if (tenantId is null || companyId is null || !Guid.TryParse(scope.PeriodId, out var period) || period == Guid.Empty)
                return Unavailable();
            var subject = ClassificationSubject.From(tenantId, companyId, scope);
            if (source is null)
            {
                if (configured || canonical is null || batches is null)
                    return Unavailable();
                // After a host configuration change even an old file could already be enrolled.
                // Without the decision store only an empty retained population proves no obligation.
                var files = await canonical.ListImportsAsync(ct).ConfigureAwait(false);
                if (files.Any(i => i.AccountingScope?.LedgerBookId == subject.LedgerBookId &&
                        i.AccountingScope.AccountingPeriodId == period &&
                        Guid.TryParse(i.FundAccountId, out var account) && account == subject.FundAccountId))
                    return Unavailable();
                if ((await batches.ReadAcceptedAsync(tenantId, companyId, scope, ct).ConfigureAwait(false)).Count > 0)
                    return Unavailable();
                return null;
            }
            var population = await source.LoadAsync(subject, period, ct).ConfigureAwait(false);
            if (population.Transactions.Count == 0 && population.CoverageIssues.Count == 0 && !population.IncludesLegacy)
                return null;
            if (ledger is null || drafts is null)
                return Unavailable();
            var s = population.Subject;
            var retained = await drafts.ListAsync(s.FundProfileId, s.LedgerBookId, ct, s.TenantId, s.CompanyId)
                .ConfigureAwait(false);
            var posted = await ledger.QueryAsync(new LedgerJournalEntryQuery(LedgerBookId: s.LedgerBookId)
            {
                FinancialAccountIds = [s.FundAccountId.ToString("D")]
            }, ct).ConfigureAwait(false);
            var disposition = new ClassificationDisposition(population, retained, posted);
            await disposition.Trades.VerifyAsync(population, posted, ledger, ct).ConfigureAwait(false);
            var decisions = population.Transactions.Select(disposition.Evaluate).ToArray();
            var unresolved = decisions.Where(d => d.Status is not (ClassificationStatus.Posted or ClassificationStatus.Excluded)).ToArray();
            var excluded = decisions.Count(d => d.Status == ClassificationStatus.Excluded);
            var blocked = unresolved.Length != 0 || population.CoverageIssues.Count != 0;
            var digest = Sha256Digest.Compute(JsonSerializer.SerializeToUtf8Bytes(new
            {
                Subject = s,
                period,
                population.Book.AccountingPolicyId,
                population.Book.AccountingPolicyVersion,
                // New rules or adjudications for a later period cannot invalidate a closed population.
                Changes = population.History.Changes.Where(c => c.EnrolledPeriod == period ||
                        c.Claim?.PeriodId == period || c.Review?.PeriodId == period ||
                        c.Separate?.PeriodId == period)
                    .Select(c => new { c.CommandId, c.RequestDigest, c.Actor }),
                population.IncludesLegacy,
                population.UnenrolledFiles,
                population.CoverageIssues,
                Rows = decisions.Select(d => new
                {
                    Source = StatementEventSelection.Of(d.Source),
                    d.Status,
                    Review = d.Review?.CommandId,
                    Rule = d.Rule?.RuleId ?? d.Recognition?.RuleId,
                    Revision = d.Rule?.Revision ?? d.Recognition?.RuleRevision,
                    Journal = d.Recognition?.JournalEntryId,
                    DraftVersion = d.Recognition is { } c && d.Status != ClassificationStatus.Posted
                        ? disposition.Draft(c.JournalEntryId)?.Version : null,
                    Sequence = d.Recognition is { } p ? disposition.Journal(p.JournalEntryId)?.GlobalSequence : null
                })
            }));
            // Unchanged cash-only periods retain their existing close fingerprint.
            var trades = decisions.Where(d => d.Trade is not null).Select(d => new { d.Source.EconomicId, d.Trade }).ToArray();
            if (trades.Length > 0)
                digest = Sha256Digest.Compute(JsonSerializer.SerializeToUtf8Bytes(new { digest, trades }));
            var ids = new[] { $"classification:{digest}" }
                .Concat(decisions.SelectMany(d => d.Trade?.Journals ?? []).Select(j => $"journal:{j.JournalId:D}"))
                .Concat(unresolved.Take(25).Select(d => $"event:{d.Source.EconomicId}")).ToArray();
            var message = $"{decisions.Length} governed activities, {decisions.Length - unresolved.Length - excluded} posted, " +
                $"{excluded} independently excluded, {unresolved.Length} unresolved, {population.CoverageIssues.Count} coverage issues. " +
                $"{population.UnenrolledFiles} legacy imports outside classification.";
            if (decisions.Count(d => d.Status == ClassificationStatus.PossibleDuplicate) is > 0 and var duplicates)
                message += $" {duplicates} possible duplicate(s) from another import need a decision.";
            return new(blocked ? "Blocked" : "Ready", at, ids, message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Unavailable();
        }
    }
}
