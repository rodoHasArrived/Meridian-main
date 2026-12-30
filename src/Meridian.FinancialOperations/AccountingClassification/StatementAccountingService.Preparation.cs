using Meridian.Contracts.Integrity;
using Meridian.Ledger;

namespace Meridian.FinancialOperations.AccountingClassification;

public sealed partial class StatementAccountingService
{
    private async Task<StatementAccountingResult> PrepareAsync(StatementAccountingCommand command,
        ClassificationPopulation population, ClassificationChange change, bool replay, CancellationToken ct)
    {
        if (command.Events is not { Count: > 0 and <= 25 } selected || selected.Any(e => e is null) ||
            selected.Select(e => e.EconomicId).Distinct(StringComparer.Ordinal).Count() != selected.Count)
            throw new ArgumentException("Select between one and 25 distinct accepted transactions.");
        var current = await projector.ReadAsync(population, ct).ConfigureAwait(false);
        var disposition = current.For(population);
        var changes = new List<ClassificationAppend>();
        var versions = new Dictionary<ClassificationSubject, int>();
        var toAdmit = new List<StatementProjection>();
        var outcomes = new Dictionary<string, StatementAccountingOutcome>(StringComparer.Ordinal);

        foreach (var selection in selected)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var transaction = selection.Resolve(population);
                var decision = disposition.Evaluate(transaction);
                if (decision is { Status: ClassificationStatus.Posted, Trade: { } trade })
                {
                    outcomes[selection.EconomicId] = new(selection.EconomicId,
                        trade.PrincipalJournalId, decision.Status.ToString(), decision.Explanation);
                    continue;
                }
                if (decision.Recognition is { } claim)
                {
                    // A restart can leave a durable reservation without a draft. Only the outflow
                    // account can resume a transfer. Rebuild from current authority before retrying.
                    if (decision.Status == ClassificationStatus.Reserved && claim.PrimaryAccountId == population.Subject.FundAccountId)
                    {
                        var author = population.History.Changes.Single(c => c.Claim?.JournalEntryId == claim.JournalEntryId).Actor;
                        toAdmit.Add(await guard.RevalidateAsync(population, current, claim, author, ct).ConfigureAwait(false));
                    }
                    else
                        outcomes[selection.EconomicId] = new(selection.EconomicId, claim.JournalEntryId,
                            decision.Status.ToString(), decision.Explanation);
                    continue;
                }
                if (replay)
                    throw new InvalidOperationException("This event was not reserved by the original command. Refresh before retrying it.");
                var proposal = await projector.ProjectAsync(population, decision, current, change.Actor,
                    change.RecordedAtUtc, ct).ConfigureAwait(false);
                if (toAdmit.Any(p => ClassificationProjectionService.SameCharge(proposal.Claim.Key, p.Claim.Key) ||
                    (proposal.Claim.RelatedJournalEntryId.HasValue &&
                    proposal.Claim.RelatedJournalEntryId == p.Claim.RelatedJournalEntryId) ||
                    (proposal.DestinationClaim is { } receiving && p.DestinationClaim?.Source.EconomicId == receiving.Source.EconomicId)))
                    throw new InvalidOperationException("Another selection already reserves that settlement or receiving event.");
                var commandId = changes.Count == 0 ? command.CommandId :
                    new Guid(Sha256Digest.ComputeBytesUtf8($"{command.CommandId:D}|{selection.EconomicId}").AsSpan(0, 16));
                Append(population, proposal.Claim, commandId);
                if (proposal.Destination is { } destination && proposal.DestinationClaim is { } other)
                    Append(destination, other, commandId);
                toAdmit.Add(proposal);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or LedgerValidationException or OverflowException)
            {
                outcomes[selection.EconomicId] = new(selection.EconomicId, null, "Blocked", ex.Message);
            }
        }

        // Durable first. The one conditional append covers every eligible event, including both
        // transfer legs. A lost response cannot leave an admitted draft without its recognition.
        if (changes.Count > 0)
            await store.AppendAsync(changes, ct).ConfigureAwait(false);
        foreach (var proposal in toAdmit)
        {
            var claim = proposal.Claim;
            var id = claim.Source.EconomicId;
            ct.ThrowIfCancellationRequested();
            try
            {
                var result = await intake.AdmitAsync(proposal.Request, ct).ConfigureAwait(false);
                if (result.Created is { } created && ClassificationDraftGuard.Matches(claim, created))
                    outcomes[id] = new(id, created.JournalEntryId, created.Status.ToString(), "Prepared for workbench review. No journal was posted.");
                else
                    outcomes[id] = new(id, claim.JournalEntryId, "Review", result.SkipReason
                        ?? "Verify the retained draft against this reservation.");
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException)
            {
                outcomes[id] = new(id, claim.JournalEntryId, "Reserved",
                    "The reservation is durable. Resume preparation after resolving the workbench interruption.");
            }
        }
        return new(command.CommandId, versions.GetValueOrDefault(population.Subject, population.History.Version),
            selected.Select(e => outcomes[e.EconomicId]).ToArray(), replay);

        void Append(ClassificationPopulation target, StatementRecognition claim, Guid commandId)
        {
            var before = versions.GetValueOrDefault(target.Subject, target.History.Version);
            var reservation = change with { CommandId = commandId, Claim = claim };
            reservation.Validate();
            changes.Add(new(target.Subject, before, reservation, target.Period.PeriodId));
            versions[target.Subject] = checked(before + 1);
        }
    }
}
