using Meridian.Contracts.Ledger;
using Meridian.FinancialOperations.AccountingClassification;
using Meridian.Storage.Ledger;

namespace Meridian.Ui.Shared.Services;

public interface IStatementClassificationDraftGuard
{
    Task ValidateAsync(ManualJournalEntryDraftDto draft, CancellationToken ct);
}

/// <summary>The original reservation and the current trusted projection must agree before any forward transition.</summary>
internal sealed class ClassificationDraftGuard(IClassificationPopulationSource source, ClassificationProjectionService projector,
    TimeProvider clock) : IStatementClassificationDraftGuard
{
    public async Task ValidateAsync(ManualJournalEntryDraftDto draft, CancellationToken ct)
    {
        if (draft.TenantId is null || draft.CompanyId is null || draft.LedgerBookId is not { } book ||
            !Guid.TryParse(draft.EntityId, out var entity) || !Guid.TryParse(draft.PeriodId, out var period))
            throw new InvalidOperationException("A statement draft must retain its exact ownership, account, book, entity and period.");
        var s = new ClassificationSubject(draft.TenantId, draft.CompanyId, draft.FundProfileId, book,
            ClassificationEvidence.PrimaryAccount(draft), entity);
        var population = await source.LoadAsync(s, period, ct).ConfigureAwait(false);
        var claim = population.History.Changes.SingleOrDefault(c => c.Claim?.JournalEntryId == draft.JournalEntryId)?.Claim;
        if (claim is null || !population.Open || !Matches(claim, draft))
            throw new InvalidOperationException("The statement draft disagrees with its reservation or the period is closed.");
        var current = await projector.ReadAsync(population, ct).ConfigureAwait(false);
        await RevalidateAsync(population, current, claim, draft.PreparedBy, ct).ConfigureAwait(false);
    }

    internal async Task<StatementProjection> RevalidateAsync(ClassificationPopulation population, ClassificationLedger current,
        StatementRecognition claim, string actor, CancellationToken ct)
    {
        var retained = population.Current(claim.Source.EconomicId, claim.Source.RevisionId);
        if (!TransactionClassifier.SameRevision(retained, claim.Source))
            throw new InvalidOperationException("The statement details changed after reservation.");
        var decision = population.Classifier.Evaluate(retained, revalidate: true);
        var live = await projector.ProjectAsync(population, decision, current, actor, clock.GetUtcNow(), ct, claim.JournalEntryId)
            .ConfigureAwait(false);
        var paired = live.Destination?.History.Changes.SingleOrDefault(c => c.Claim?.JournalEntryId == claim.JournalEntryId)?.Claim;
        if (!Equivalent(claim, live.Claim) ||
            (live.DestinationClaim is { } other && (paired is null || !Equivalent(paired, other))))
            throw new InvalidOperationException("Source, rule, policy, chart, account or projected lines changed. Review the original reservation.");
        return live;
    }

    private static bool Equivalent(StatementRecognition prior, StatementRecognition current) =>
        prior.PeriodId == current.PeriodId && prior.JournalEntryId == current.JournalEntryId && prior.Key == current.Key &&
        TransactionClassifier.SameRevision(prior.Source, current.Source) && prior.Treatment == current.Treatment &&
        prior.RuleId == current.RuleId && prior.RuleRevision == current.RuleRevision && prior.PolicyId == current.PolicyId &&
        prior.PolicyVersion == current.PolicyVersion && prior.ChartVersion == current.ChartVersion &&
        prior.FundProfileId == current.FundProfileId && prior.LedgerBookId == current.LedgerBookId &&
        prior.OrganizationId == current.OrganizationId &&
        prior.PrimaryAccountId == current.PrimaryAccountId && prior.RelatedJournalEntryId == current.RelatedJournalEntryId &&
        prior.Lines.SequenceEqual(current.Lines) && prior.EvidenceLinks.SequenceEqual(current.EvidenceLinks);

    internal static bool Matches(StatementRecognition claim, ManualJournalEntryDraftDto draft)
    {
        if (draft.FundProfileId != claim.FundProfileId || draft.LedgerBookId != claim.LedgerBookId ||
            draft.JournalEntryId != claim.JournalEntryId || draft.AccountingBasis != AccountingBasisKindDto.Primary ||
            !Guid.TryParse(draft.PeriodId, out var period) || period != claim.PeriodId ||
            draft.AccountingDate != claim.Source.Record.TradeDate || draft.TreasuryContext?.EffectiveDate != draft.AccountingDate ||
            draft.TreasuryContext.IdempotencyKey != claim.Key || draft.Currency != claim.Source.Record.Currency ||
            draft.RebookedFromJournalEntryId is not null || draft.ReversalOfJournalEntryId is not null ||
            draft.Lines.Count != claim.Lines.Count || !claim.EvidenceLinks.All(draft.EvidenceLinks.Contains) ||
            !draft.EvidenceLinks.Where(ClassificationEvidence.IsLink).All(claim.EvidenceLinks.Contains))
            return false;
        return claim.Lines.Zip(draft.Lines).All(x =>
            x.Second.Dimensions?.FundId == claim.FundProfileId && x.Second.Dimensions?.BookId == claim.LedgerBookId.ToString("D") &&
            x.Second.Dimensions?.OrganizationId == claim.OrganizationId.ToString("D") &&
            x.First.AccountPath == x.Second.AccountPath && x.First.FinancialAccountId == x.Second.LedgerAccountFinancialAccountId &&
            x.First.Symbol == x.Second.LedgerAccountSymbol && x.First.SecurityId == x.Second.LedgerAccountSecurityId &&
            x.First.SecurityId == x.Second.SecurityId && x.Second.Currency == draft.Currency && x.Second.TransactionCurrency is null &&
            x.Second.Side == (x.First.Debit > 0 ? AccountingTemplateLineSideDto.Debit : AccountingTemplateLineSideDto.Credit) &&
            x.Second.Amount == x.First.Debit + x.First.Credit && x.Second.EvidenceLink == claim.EvidenceLinks.FirstOrDefault());
    }

    internal static bool Posted(StatementRecognition claim, LedgerJournalEntryRecord journal)
    {
        var entry = journal.Entry;
        if (journal.PeriodId != claim.PeriodId || journal.AccountingBasis != AccountingBasisKindDto.Primary ||
            entry.JournalEntryId != claim.JournalEntryId || entry.Metadata.IdempotencyKey != claim.Key ||
            entry.Metadata.EffectiveDate != claim.Source.Record.TradeDate || entry.Lines.Count != claim.Lines.Count ||
            !claim.EvidenceLinks.All(link => entry.Metadata.EvidenceReferences.Any(e => e.Uri == link)))
            return false;
        var remaining = entry.Lines.ToList();
        foreach (var expected in claim.Lines)
        {
            var match = remaining.FindIndex(l => l.Dimensions?.FundId == claim.FundProfileId &&
                l.Dimensions?.BookId == claim.LedgerBookId.ToString("D") && l.Dimensions?.OrganizationId == claim.OrganizationId.ToString("D") &&
                l.Account.Name == expected.AccountName &&
                l.Account.FinancialAccountId == expected.FinancialAccountId && l.Account.SecurityId == expected.SecurityId &&
                l.Account.Symbol == expected.Symbol && l.Account.AccountType.ToString() == expected.AccountType &&
                l.Debit == expected.Debit && l.Credit == expected.Credit);
            if (match < 0)
                return false;
            remaining.RemoveAt(match);
        }
        return true;
    }
}
