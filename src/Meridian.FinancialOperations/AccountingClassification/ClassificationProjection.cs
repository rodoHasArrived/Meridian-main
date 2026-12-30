using Meridian.Contracts.Ledger;
using Meridian.Ledger;
using Meridian.Storage.Ledger;

namespace Meridian.FinancialOperations.AccountingClassification;

/// <summary>Read-only evidence used by preview, preparation, resumption and the workbench posting guard.</summary>
internal sealed record ClassificationLedger(
    AccountingConfigurationWorkspaceDto Workspace,
    IReadOnlyList<ManualJournalEntryDraftDto> Drafts,
    IReadOnlyList<LedgerJournalEntryRecord> Posted)
{
    private ClassificationDisposition? _disposition;

    /// <summary>Indexes a population once. Preview and preparation evaluate every row against the same evidence.</summary>
    internal ClassificationDisposition For(ClassificationPopulation population) =>
        ReferenceEquals(_disposition?.Population, population) ? _disposition : _disposition = new(population, Drafts, Posted);

    internal ManualJournalEntryDraftDto? Draft(Guid id) => Drafts.SingleOrDefault(d => d.JournalEntryId == id);
    internal LedgerJournalEntryRecord? Journal(Guid id) => Posted.SingleOrDefault(j => j.Entry.JournalEntryId == id);

    internal static bool Pending(ManualJournalEntryDraftDto draft) =>
        draft.Status is ManualJournalEntryStatusDto.Draft or ManualJournalEntryStatusDto.NeedsFix
            or ManualJournalEntryStatusDto.Submitted or ManualJournalEntryStatusDto.Approved;

    internal void CheckChart(ClassificationPopulation population)
    {
        var s = population.Subject;
        if (Workspace.Status != AccountingConfigurationStatusDto.Active ||
            string.IsNullOrWhiteSpace(Workspace.ConfigurationVersion) || Workspace.FundProfileId != s.FundProfileId ||
            Workspace.LedgerBookId != s.LedgerBookId ||
            (Workspace.TenantId is not null && Workspace.TenantId != s.TenantId) ||
            (Workspace.CompanyId is not null && Workspace.CompanyId != s.CompanyId) ||
            population.Book.AccountingBasis != AccountingBasisKindDto.Primary ||
            string.IsNullOrWhiteSpace(population.Book.AccountingPolicyId) ||
            string.IsNullOrWhiteSpace(population.Book.AccountingPolicyVersion))
            throw new InvalidOperationException("An active scoped chart, primary ledger and accounting policy are required.");
    }

    internal RecognitionLine RequirePath(LedgerAccount account, decimal debit, decimal credit, string path)
    {
        // Only an unambiguous exact or generic typed node can back the intake's selected chart path.
        var candidates = Workspace.ChartOfAccounts.Where(n => !n.IsArchived &&
            string.Equals(n.AccountName, account.Name, StringComparison.OrdinalIgnoreCase) &&
            (n.Symbol is null || string.Equals(n.Symbol, account.Symbol, StringComparison.OrdinalIgnoreCase)) &&
            (n.FinancialAccountId is null || string.Equals(n.FinancialAccountId, account.FinancialAccountId,
                StringComparison.OrdinalIgnoreCase))).ToArray();
        var exact = candidates.Where(n => string.Equals(n.Symbol, account.Symbol, StringComparison.OrdinalIgnoreCase)
            && string.Equals(n.FinancialAccountId, account.FinancialAccountId, StringComparison.OrdinalIgnoreCase)).ToArray();
        var matches = exact.Length == 0 ? candidates : exact;
        if (matches.Length != 1 || matches[0].Path != path || string.IsNullOrWhiteSpace(path) ||
            !string.Equals(matches[0].AccountType, account.AccountType.ToString(), StringComparison.OrdinalIgnoreCase) ||
            Workspace.ChartOfAccounts.Count(n => !n.IsArchived && string.Equals(n.Path, path, StringComparison.OrdinalIgnoreCase)) != 1)
            throw new InvalidOperationException($"Map exactly one active {account.AccountType} chart path for {account.Name}.");
        return new(account.Name, account.FinancialAccountId, account.Symbol, account.SecurityId,
            debit, credit, path, account.AccountType.ToString());
    }
}

/// <summary>Both legs of a transfer are reserved with one workbench identity before intake.</summary>
internal sealed record StatementProjection(
    StatementDraftRequest Request, StatementRecognition Claim,
    ClassificationPopulation? Destination = null, StatementRecognition? DestinationClaim = null);

public sealed partial class ClassificationProjectionService(
    ILedgerJournalStore ledger, IAccountingConfigurationService configuration, IManualJournalEntryDraftStore drafts,
    IClassificationPopulationSource populations, IStatementJournalPreview journal)
{
    internal async Task<ClassificationLedger> ReadAsync(ClassificationPopulation population, CancellationToken ct)
    {
        var s = population.Subject;
        var workspace = await configuration.GetWorkspaceAsync(s.FundProfileId, s.LedgerBookId, ct, s.TenantId, s.CompanyId)
            .ConfigureAwait(false);
        var retained = await drafts.ListAsync(s.FundProfileId, s.LedgerBookId, ct, s.TenantId, s.CompanyId)
            .ConfigureAwait(false);
        var entries = await ledger.QueryAsync(new LedgerJournalEntryQuery(LedgerBookId: s.LedgerBookId)
        {
            FinancialAccountIds = [s.FundAccountId.ToString("D")]
        }, ct).ConfigureAwait(false);
        var current = new ClassificationLedger(workspace, retained, entries.Where(e => e.AccountingBasis == population.Book.AccountingBasis).ToArray());
        await current.For(population).Trades.VerifyAsync(population, current.Posted, ledger, ct).ConfigureAwait(false);
        return current;
    }

    private static AutomatedJournalDraft WithReportingScope(AutomatedJournalDraft draft, ClassificationSubject subject, Guid organization)
    {
        var book = subject.LedgerBookId.ToString("D");
        var owner = organization.ToString("D");
        var lines = draft.Lines.Select(line =>
        {
            var dimensions = line.dimensions ?? new LedgerLineDimensionSet();
            if (Conflicts(dimensions.FundId, subject.FundProfileId) || Conflicts(dimensions.BookId, book)
                || Conflicts(dimensions.OrganizationId, owner))
                throw new InvalidOperationException("A projected line disagrees with the reporting fund, book or organization.");
            return (line.account, line.debit, line.credit, (LedgerLineDimensionSet?)(dimensions with
            {
                FundId = subject.FundProfileId,
                BookId = book,
                OrganizationId = owner
            }));
        }).ToArray();
        return draft with { Lines = lines };

        static bool Conflicts(string? actual, string expected) =>
            !string.IsNullOrWhiteSpace(actual) && !string.Equals(actual, expected, StringComparison.Ordinal);
    }

    internal async Task<StatementProjection> ProjectAsync(ClassificationPopulation population, ClassificationDecision decision,
        ClassificationLedger current, string actor, DateTimeOffset at, CancellationToken ct, Guid? validating = null)
    {
        if (decision.Status != ClassificationStatus.Classified || decision.Treatment is not { } treatment)
            throw new InvalidOperationException(decision.Explanation);
        if (population.CoverageIssues.Count != 0)
            throw new InvalidOperationException("Resolve conflicting or incomplete accepted data before preparing journals.");
        current.CheckChart(population);
        var s = population.Subject;
        var book = population.Book;
        if (population.OrganizationId is not { } organizationId || organizationId == Guid.Empty)
            throw new InvalidOperationException("Resolve the ledger book's reporting organization before preparing journals.");
        var account = s.FundAccountId.ToString("D");
        var row = decision.Source.Record;
        var period = population.Period;
        var key = ClassificationEvidence.KeyPrefix + decision.Source.EconomicId;
        var amount = Math.Abs(row.CashAmount);
        var date = row.TradeDate;
        var title = $"{treatment} • {decision.Source.Institution} • {row.ExternalTransactionId ?? decision.Source.EconomicId}";
        var journalEvent = new AutomatedJournalEvent(AutomatedJournalEventKind.CashInterestCredited,
            string.IsNullOrWhiteSpace(row.Symbol) ? book.BaseCurrency : row.Symbol, amount,
            new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero), account, title,
            row.SecurityId, decision.Source.EconomicId, date, key);

        ClassificationPopulation? destination = null;
        ClassificationDecision? other = null;
        AutomatedJournalDraft draft;
        IReadOnlyDictionary<string, AutomatedJournalEvidenceAssessmentDto>? assessments = null;
        switch (treatment)
        {
            case StatementTreatment.CashInterest:
                draft = AutomatedJournalDraftProjector.Project(journalEvent);
                break;
            case StatementTreatment.Commission:
            case StatementTreatment.WithholdingTax:
                draft = CashPayment(journalEvent, decision, current, validating);
                break;
            case StatementTreatment.BorrowFee:
            case StatementTreatment.PaymentInLieu:
                draft = await ShortCarryAsync(population, decision, actor, at, ct).ConfigureAwait(false);
                break;
            case StatementTreatment.DividendDeclaration:
            case StatementTreatment.DividendReceipt:
                (draft, assessments) = await DividendAsync(population, decision, current, actor, at, validating, ct)
                    .ConfigureAwait(false);
                break;
            case StatementTreatment.InternalTransfer:
                (draft, destination, other) = await TransferAsync(population, decision, journalEvent, validating, ct)
                    .ConfigureAwait(false);
                break;
            default:
                throw new InvalidOperationException("This treatment has no authorized projector.");
        }

        if (destination is not null && destination.OrganizationId != organizationId)
            throw new InvalidOperationException("Both transfer accounts must resolve to the same reporting organization.");
        draft = WithReportingScope(draft, s, organizationId);
        draft = ClassificationEvidence.Attach(draft, s.FundAccountId, decision, other, at, actor);
        if (draft.Event.Amount != amount || draft.Metadata.EffectiveDate != date || !draft.IsBalanced ||
            draft.TotalDebits <= 0 || draft.Lines.Count < 2 || draft.Lines.Any(l => l.debit < 0 || l.credit < 0 ||
                (l.debit == 0) == (l.credit == 0) ||
                LedgerCurrencyRounding.RoundCurrency(l.debit + l.credit, book.BaseCurrency) != l.debit + l.credit))
            throw new InvalidOperationException("The projected date, amount, currency precision or journal balance is invalid.");
        var request = new StatementDraftRequest(s, period.PeriodId, book.BaseCurrency, book.AccountingBasis, draft, actor, assessments);
        var preview = journal.Preview(request, current.Workspace.ChartOfAccounts);
        var lines = draft.Lines.Select((l, i) => current.RequirePath(l.account, l.debit, l.credit, preview.Lines[i].AccountPath)).ToArray();
        var claim = new StatementRecognition(period.PeriodId, decision.Source, treatment,
            decision.Rule?.RuleId, decision.Rule?.Revision, draft.Event.IdempotencyKey!, preview.JournalEntryId, lines,
            preview.EvidenceLinks, book.AccountingPolicyId, book.AccountingPolicyVersion,
            current.Workspace.ConfigurationVersion, decision.Explanation, s.FundAccountId,
            s.FundProfileId, s.LedgerBookId, organizationId, decision.Review?.Review?.RelatedJournalEntryId);
        CheckRecognition(population, current, claim, validating);
        if (destination is null || other is null)
            return new(request, claim);
        var otherClaim = claim with
        {
            Source = other.Source,
            Explanation = other.Explanation,
            RuleId = other.Rule?.RuleId,
            RuleRevision = other.Rule?.Revision
        };
        var receivingLedger = await ReadAsync(destination, ct).ConfigureAwait(false);
        CheckRecognition(destination, receivingLedger, otherClaim, validating);
        return new(request, claim, destination, otherClaim);
    }

    internal static bool SameCharge(string left, string? right)
    {
        if (left == right)
            return true;
        if (!left.StartsWith(ShortCarryDraftBuilder.IdempotencyPrefix, StringComparison.Ordinal) ||
            right?.StartsWith(ShortCarryDraftBuilder.IdempotencyPrefix, StringComparison.Ordinal) != true)
            return false;
        // Replacing the lender attachment changes the instruction fingerprint. The lot,
        // charge kind and overlapping service dates still describe the same obligation.
        var first = left.Split('|');
        var second = right.Split('|');
        return first.Length == 6 && second.Length == 6 && first[1] == second[1] && first[2] == second[2] &&
            string.CompareOrdinal(first[3], second[4]) < 0 && string.CompareOrdinal(second[3], first[4]) < 0;
    }

    private static void CheckRecognition(ClassificationPopulation population, ClassificationLedger current,
        StatementRecognition claim, Guid? validating)
    {
        // Preview, preparation, resumption and workbench posting all pass here, for each leg of a transfer.
        if (claim.Treatment == StatementTreatment.Commission && current.For(population).Trades.IncludesCharge(claim.Source))
            throw new InvalidOperationException(StatementTradeLedger.ChargeConflict);
        if (current.For(population).Duplicates(claim.Source) is { Count: > 0 } matches)
            throw new InvalidOperationException(ClassificationDisposition.Describe(matches));
        var tx = ClassificationEvidence.Link("FinancialTransaction", claim.Source.EconomicId);
        var row = claim.Source.Record;
        var accountId = population.Subject.FundAccountId.ToString("D");
        var cash = LedgerAccounts.CashAccount(accountId);
        var involvesCash = claim.Lines.Any(l => l.AccountName == cash.Name && l.FinancialAccountId == accountId);
        if (population.History.Changes.Any(c => c.Claim is { } prior &&
                prior.JournalEntryId != validating && (SameCharge(claim.Key, prior.Key) || claim.RelatedJournalEntryId.HasValue &&
                    prior.RelatedJournalEntryId == claim.RelatedJournalEntryId)) ||
            current.Posted.Any(p => p.Entry.JournalEntryId == claim.JournalEntryId ||
                SameCharge(claim.Key, p.Entry.Metadata.IdempotencyKey) ||
                p.Entry.Metadata.EvidenceReferences.Any(e => e.Uri == tx) ||
                (!string.IsNullOrWhiteSpace(row.ExternalTransactionId) &&
                    p.Entry.Metadata.Tags?.GetValueOrDefault("externalTransactionId") == row.ExternalTransactionId) ||
                (involvesCash && p.Entry.Metadata.EffectiveDate == row.TradeDate &&
                    p.Entry.Lines.Any(l => l.Account == cash && l.Debit - l.Credit == row.CashAmount) &&
                    !p.Entry.Metadata.EvidenceReferences.Any(e => e.SubjectType == "FinancialTransaction"))) ||
            current.Drafts.Any(d => d.JournalEntryId != validating &&
                (d.JournalEntryId == claim.JournalEntryId || SameCharge(claim.Key, d.TreasuryContext?.IdempotencyKey) ||
                    d.EvidenceLinks.Contains(tx) || (involvesCash && ClassificationLedger.Pending(d) &&
                    !ClassificationEvidence.IsProtected(d) && d.AccountingDate == row.TradeDate &&
                    d.Lines.Any(l => l.LedgerAccountFinancialAccountId == accountId &&
                        (l.Side == AccountingTemplateLineSideDto.Debit ? l.Amount : -l.Amount) == row.CashAmount &&
                        current.Workspace.ChartOfAccounts.Any(n => n.Path == l.AccountPath && n.AccountName == cash.Name))))))
            throw new InvalidOperationException("A pending, reserved or posted journal may already account for this activity. Review it before proceeding.");
    }
}
