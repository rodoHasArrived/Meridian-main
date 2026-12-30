using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Workstation;
using Meridian.Ledger;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.Reporting;
using static Meridian.FinancialOperations.AccountingClassification.StatementAccountingPreviewLine;

namespace Meridian.FinancialOperations.AccountingClassification;

public sealed partial class StatementAccountingService(
    IClassificationPopulationSource source, IClassificationStore store, ClassificationProjectionService projector,
    ClassificationDraftGuard guard, IStatementDraftIntake intake, TimeProvider clock,
    IReportingReleaseConsistencyGate? closeGate = null)
{
    private Task<ClassificationPopulation> LoadAsync(CloseReadinessScopeDto scope, string tenant, string company, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var subject = ClassificationSubject.From(tenant, company, scope);
        return Guid.TryParse(scope.PeriodId, out var period) && period != Guid.Empty
            ? source.LoadAsync(subject, period, ct)
            : throw new ArgumentException("Select an accounting period.");
    }

    public async Task<StatementAccountingWorkspace> GetAsync(CloseReadinessScopeDto scope, string tenant,
        string company, CancellationToken ct)
    {
        var population = await LoadAsync(scope, tenant, company, ct).ConfigureAwait(false);
        var current = await projector.ReadAsync(population, ct).ConfigureAwait(false);
        var disposition = current.For(population);
        var rows = new List<StatementAccountingRow>(population.Transactions.Count);
        foreach (var accepted in population.Transactions)
        {
            ct.ThrowIfCancellationRequested();
            var decision = disposition.Evaluate(accepted);
            var row = accepted.Record;
            var matches = disposition.Duplicates(accepted);
            var claim = decision.Recognition;
            var draft = claim is null ? null : disposition.Draft(claim.JournalEntryId);
            rows.Add(new(StatementEventSelection.Of(accepted), accepted.Institution, accepted.RunId,
                accepted.BatchId == Guid.Empty ? null : accepted.BatchId, row.ExternalTransactionId, row.TradeDate,
                row.Currency, Amount(row.CashAmount), TransactionClassifier.Movement(accepted, population.Subject.FundAccountId).TransactionType,
                row.Description, row.Symbol, decision.Trade?.SecurityId ?? row.SecurityId, decision.Status, decision.Explanation, decision.Treatment,
                decision.Rule?.RuleId ?? claim?.RuleId, decision.Rule?.Revision ?? claim?.RuleRevision,
                claim?.JournalEntryId, draft?.Status.ToString(), decision.Review?.Actor, decision.Review?.EvidenceId)
            {
                IsTrade = StatementTradeLedger.IsTrade(accepted),
                CanExclude = decision.Status != ClassificationStatus.Posted && disposition.CanExclude(accepted, claim),
                Trade = decision.Trade is { } trade
                    ? new(Amount(row.Quantity), Amount(row.Price), Amount(trade.Fees), row.SettlementDate,
                        row.Quantity < 0, trade.FromOrder, trade.SelfAttested, Amount(trade.Cash),
                        trade.ReliefMethod, trade.PolicyRevision, Amount(trade.Basis),
                        trade.NetGain is { } gain ? Amount(gain) : null,
                        row.ReportedRealizedGain is { } reported ? Amount(reported) : null,
                        [.. trade.Lots.Select(l => new StatementLotReview(l.LotId, l.Name, l.Acquired, Amount(l.Quantity), Amount(l.Basis)))],
                        [.. trade.Journals.Select(j => j.JournalId)], [.. trade.Journals.Select(j => j.MutationBatchId).OfType<Guid>()])
                    : null,
                Duplicates = matches.Take(StatementAccountingRow.MaxDuplicates).Select(m => new StatementDuplicate(m.EconomicId,
                    m.Institution, m.RunId, m.BatchId == Guid.Empty ? null : m.BatchId, m.Record.ExternalTransactionId,
                    m.Record.TradeDate, m.Record.Description, disposition.Evaluate(m).Status)).ToArray(),
                DuplicateCount = matches.Count,
                DuplicateFingerprint = ClassificationDuplicates.Fingerprint(matches)
            });
        }
        var history = population.History;
        var audit = history.Changes.Where(c => c.Rules is not null || c.EnrolledPeriod == population.Period.PeriodId ||
            c.Separate?.PeriodId == population.Period.PeriodId ||
            c.Review?.PeriodId == population.Period.PeriodId || c.Claim?.PeriodId == population.Period.PeriodId)
            .Reverse().Select(c =>
            {
                var rule = c.Rules?.LastOrDefault();
                var sourceEvent = c.Review?.Source ?? c.Claim?.Source ?? c.Separate?.Source;
                return new StatementAccountingAudit(c.CommandId, c.RecordedAtUtc, c.Actor, c.Rationale, c.EvidenceId,
                    rule?.State.ToString() ?? c.Review?.Action.ToString() ??
                        (c.Separate is not null ? nameof(StatementAccountingAction.ConfirmSeparate) : c.Claim is null ? "EnrollFiles" : "Prepare"),
                    sourceEvent?.EconomicId, sourceEvent?.RevisionId, rule?.RuleId ?? c.Claim?.RuleId,
                    rule?.Revision ?? c.Claim?.RuleRevision, c.Claim?.JournalEntryId);
            }).ToArray();
        return new(scope, history.Version, population.Period.Label, population.Open, population.Book.BaseCurrency,
            population.Book.AccountingPolicyId, population.Book.AccountingPolicyVersion, population.IncludesLegacy,
            population.UnenrolledFiles, population.CoverageIssues, history.Rules, rows, audit);
    }

    public async Task<StatementAccountingSimulation> SimulateAsync(StatementAccountingSimulationRequest request,
        string tenant, string company, string actor, CancellationToken ct)
    {
        var population = await LoadAsync(request.Scope, tenant, company, ct).ConfigureAwait(false);
        var current = await projector.ReadAsync(population, ct).ConfigureAwait(false);
        var disposition = current.For(population);
        var history = population.History;
        var at = clock.GetUtcNow();
        var candidate = request.Definition is null ? null : AccountingRuleBook.Draft(history.Rules,
            request.RuleId ?? Guid.NewGuid(), request.Definition, actor, "Read-only replay", "simulation", at);
        var promotion = candidate is null ? null :
            AccountingRuleBook.Replay(candidate, TransactionClassifier.Adjudications(history));
        var classifier = population.Classifier;
        var accepted = request.Events is null ? population.Transactions :
            request.Events.Distinct().Select(e => e.Resolve(population)).ToArray();
        var rows = new List<StatementAccountingPreview>();
        decimal debits = 0, credits = 0;
        foreach (var transaction in accepted)
        {
            ct.ThrowIfCancellationRequested();
            var prior = disposition.Evaluate(transaction);
            var outcome = candidate is null ? prior : classifier.Simulate(transaction, candidate);
            if (outcome is null)
                continue;
            if (outcome.Recognition is not null)
                outcome = prior;
            outcome = disposition.Hold(outcome);
            IReadOnlyList<RecognitionLine> lines = [];
            if (outcome.Status == ClassificationStatus.Classified)
            {
                try
                {
                    var preview = await projector.ProjectAsync(population, outcome, current, actor, at, ct).ConfigureAwait(false);
                    lines = preview.Claim.Lines;
                    debits += lines.Sum(l => l.Debit);
                    credits += lines.Sum(l => l.Credit);
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or LedgerValidationException or OverflowException)
                {
                    outcome = outcome with { Status = ClassificationStatus.MissingEvidence, Explanation = ex.Message };
                }
            }
            rows.Add(new(transaction.EconomicId, prior.Status, outcome.Status, outcome.Treatment, outcome.Explanation,
                prior.Status != outcome.Status || prior.Treatment != outcome.Treatment, lines.Select(From).ToArray()));
        }
        return new(history.Version, accepted.Count, rows.Count, rows.Count(r => r.Changed),
            rows.Count(r => r.Status == ClassificationStatus.Ambiguous), rows.Count(r => r.Lines.Count > 0),
            population.Book.BaseCurrency, Amount(debits), Amount(credits), promotion, rows);
    }

    public async Task<StatementAccountingResult> ExecuteAsync(StatementAccountingCommand request,
        string tenant, string company, string actor, CancellationToken ct)
    {
        if (!Guid.TryParse(request.Scope?.PeriodId, out var periodKey) || periodKey == Guid.Empty)
            throw new ArgumentException("Select an accounting period.");
        // Only mutations acquire the final close fence. Reads can be called from within the same fence.
        await using var lease = closeGate is null ? null :
            await closeGate.AcquireAsync(periodKey.ToString("D"), ct).ConfigureAwait(false);
        var population = await LoadAsync(request.Scope!, tenant, company, ct).ConfigureAwait(false);
        var history = population.History;
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        var digest = Sha256Digest.Compute(JsonSerializer.SerializeToUtf8Bytes(request));
        var existing = history.Existing(request.CommandId, digest, actor);
        if (existing is not null && request.Action != StatementAccountingAction.Prepare)
            return new(request.CommandId, history.Version, [], Replayed: true);
        if (!population.Open)
            throw new InvalidOperationException("Only an open accounting period permits classification changes.");
        if (existing is null && request.ExpectedVersion != history.Version)
            throw new InvalidOperationException("The classification history changed. Refresh the workspace.");
        if (request.CommandId == Guid.Empty || !Enum.IsDefined(request.Action))
            throw new ArgumentException("A valid action and command identity are required.");
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Rationale);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.EvidenceId);
        var change = new ClassificationChange(request.CommandId, digest, actor, clock.GetUtcNow(),
            request.Rationale.Trim(), request.EvidenceId.Trim());
        var period = population.Period.PeriodId;
        var id = request.RuleId.GetValueOrDefault();
        var revision = request.RuleRevision.GetValueOrDefault();
        switch (request.Action)
        {
            case StatementAccountingAction.EnrollFiles:
                if (population.IncludesLegacy)
                    throw new InvalidOperationException("All retained files for this period are already enrolled.");
                change = change with { EnrolledPeriod = period };
                break;
            case StatementAccountingAction.SaveRule:
                var draft = AccountingRuleBook.Draft(history.Rules, request.RuleId ?? request.CommandId,
                    request.Definition ?? throw new ArgumentException("Supply a rule definition."),
                    actor, change.Rationale, change.EvidenceId, change.RecordedAtUtc);
                if (draft.Definition.Currency != population.Book.BaseCurrency ||
                    draft.Definition.PolicyId is { } policy && policy != population.Book.AccountingPolicyId)
                    throw new ArgumentException("The rule must match the selected book currency and accounting policy.");
                change = change with { Rules = [draft] };
                break;
            case StatementAccountingAction.ApproveRule:
                change = change with
                {
                    Rules = AccountingRuleBook.Approve(history.Rules, id, revision,
                    actor, change.RecordedAtUtc, TransactionClassifier.Adjudications(history))
                };
                break;
            case StatementAccountingAction.RetireRule:
                change = change with
                {
                    Rules = [AccountingRuleBook.Retire(history.Rules, id, revision,
                    request.RetireFrom ?? throw new ArgumentException("Supply a retirement date."))]
                };
                break;
            case StatementAccountingAction.Prepare:
                return await PrepareAsync(request, population, change, existing is not null, ct).ConfigureAwait(false);
            case StatementAccountingAction.ConfirmSeparate:
                change = await ConfirmSeparateAsync(population, request, change, ct).ConfigureAwait(false);
                break;
            default:
                change = await ReviewAsync(population, request, change, ct).ConfigureAwait(false);
                break;
        }
        change.Validate();
        await store.AppendAsync([new(population.Subject, history.Version, change, period)], ct).ConfigureAwait(false);
        return new(request.CommandId, history.Version + 1, []);
    }

    private async Task<ClassificationChange> ConfirmSeparateAsync(ClassificationPopulation population,
        StatementAccountingCommand request, ClassificationChange change, CancellationToken ct)
    {
        if (request.Events is not [var selected] || selected is null)
            throw new ArgumentException("Select one accepted event for an explicit review.");
        var transaction = selected.Resolve(population);
        var current = await projector.ReadAsync(population, ct).ConfigureAwait(false);
        var matches = current.For(population).Duplicates(transaction);
        // An import can add a match without changing the decision history, so the version alone is not enough.
        if (matches.Count == 0 || ClassificationDuplicates.Fingerprint(matches) != request.DuplicateFingerprint)
            throw new InvalidOperationException("The matching activity changed. Refresh and review it.");
        return change with
        {
            Separate = new(population.Period.PeriodId, transaction, matches.Select(StatementEventRevision.Of).ToArray())
        };
    }

    private async Task<ClassificationChange> ReviewAsync(ClassificationPopulation population, StatementAccountingCommand request,
        ClassificationChange change, CancellationToken ct)
    {
        if (request.Events is not [var selected] || selected is null)
            throw new ArgumentException("Select one accepted event for an explicit review.");
        var transaction = selected.Resolve(population);
        var current = await projector.ReadAsync(population, ct).ConfigureAwait(false);
        var disposition = current.For(population);
        var existing = disposition.Evaluate(transaction);
        var action = request.Action switch
        {
            StatementAccountingAction.Adjudicate => ClassificationReviewAction.Adjudicate,
            StatementAccountingAction.Reject => ClassificationReviewAction.Reject,
            StatementAccountingAction.RequestExclusion => ClassificationReviewAction.RequestExclusion,
            StatementAccountingAction.ApproveExclusion => ClassificationReviewAction.ApproveExclusion,
            _ => throw new ArgumentException("Unknown review action.")
        };
        AcceptedFinancialTransaction? kept = null;
        if (action is ClassificationReviewAction.RequestExclusion or ClassificationReviewAction.ApproveExclusion)
        {
            var keptId = action == ClassificationReviewAction.RequestExclusion ? request.CounterpartyEconomicId
                : existing.Review?.Review?.CounterpartyEconomicId;
            // Rechecked at approval. Two rows can never both be excluded as copies of each other.
            if (!string.IsNullOrWhiteSpace(keptId))
                kept = disposition.Duplicates(transaction).FirstOrDefault(m => m.EconomicId == keptId)
                    ?? throw new InvalidOperationException("The selected activity no longer matches this one. Refresh and review both.");
            if (kept is not null && !StatementTradeLedger.CanRepeat(transaction, kept))
                throw new InvalidOperationException("A trade can only repeat a trade from another import with the same security, direction, dates, quantity, price, costs and gain.");
            if (!disposition.CanExclude(transaction, existing.Recognition))
                throw new InvalidOperationException(existing.Recognition is null
                    ? "This trade is posted. Complete the correction of the posted journal before excluding it."
                    : "Reject the draft or complete its reversal or rebook before excluding this event.");
            if (action == ClassificationReviewAction.ApproveExclusion)
            {
                if (existing.Status != ClassificationStatus.ExclusionPending || existing.Review is not { } pending)
                    throw new InvalidOperationException("Request an exclusion for this exact source revision first.");
                if (string.Equals(pending.Actor.Trim(), change.Actor.Trim(), StringComparison.OrdinalIgnoreCase))
                    throw new UnauthorizedAccessException("A second reviewer must confirm this exclusion.");
            }
        }
        else if (StatementTradeLedger.IsTrade(transaction))
            throw new InvalidOperationException("Review purchases and sales in Accounting → Close. A trade cannot be classified as a separate cash movement.");
        else if (existing.Recognition is not null)
            throw new InvalidOperationException("Review the original workbench journal before changing a reserved event.");
        var treatment = action == ClassificationReviewAction.Adjudicate ? request.Treatment : null;
        if (action == ClassificationReviewAction.Adjudicate && treatment is null)
            throw new ArgumentException("Choose an accounting treatment.");
        var review = new ClassificationReview(population.Period.PeriodId, transaction, population.Book.AccountingPolicyId, action, treatment,
            CounterpartyEconomicId: kept?.EconomicId, CounterpartyRevisionId: kept?.RevisionId);
        if (treatment == StatementTreatment.InternalTransfer)
        {
            if (request.CounterpartyAccountId is not { } account || account == Guid.Empty ||
                account == population.Subject.FundAccountId || string.IsNullOrWhiteSpace(request.CounterpartyEconomicId))
                throw new ArgumentException("Select the other eligible account and its accepted event identity.");
            var destination = await source.LoadAsync(population.Subject with { FundAccountId = account }, review.PeriodId, ct)
                .ConfigureAwait(false);
            var other = destination.Transactions.SingleOrDefault(t => t.EconomicId == request.CounterpartyEconomicId);
            if (other is null || !destination.Open || other.Record.CashAmount != -transaction.Record.CashAmount ||
                other.Record.Currency != transaction.Record.Currency || other.Record.TradeDate != transaction.Record.TradeDate ||
                destination.Classifier.Evaluate(other).Recognition is not null)
                throw new InvalidOperationException("The receiving event is already reserved or does not match this transfer.");
            review = review with
            {
                CounterpartyAccountId = account,
                CounterpartyEconomicId = other.EconomicId,
                CounterpartyRevisionId = other.RevisionId
            };
        }
        if (treatment is StatementTreatment.BorrowFee or StatementTreatment.PaymentInLieu)
            review = review with
            {
                ShortCarry = request.ShortCarry?.Instruction(treatment.Value, population.Book.BaseCurrency, change.EvidenceId)
                    ?? throw new ArgumentException("Supply the lot and lender terms.")
            };
        if (treatment is StatementTreatment.Commission or StatementTreatment.WithholdingTax)
            review = review with { RelatedJournalEntryId = request.RelatedJournalEntryId };
        if (treatment == StatementTreatment.DividendDeclaration && !string.IsNullOrWhiteSpace(request.PositionRunId))
            review = review with { PositionRunId = request.PositionRunId.Trim() };
        change = change with { Review = review };
        if (action == ClassificationReviewAction.Adjudicate)
        {
            var updated = population.History with { Changes = [.. population.History.Changes, change] };
            var decision = (population with { History = updated }).Classifier.Evaluate(transaction);
            if (decision.Status != ClassificationStatus.Classified)
                throw new InvalidOperationException(decision.Explanation);
        }
        return change;
    }
}
