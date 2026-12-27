using Meridian.Contracts.Ledger;
using Meridian.Contracts.Operations;
using Meridian.Contracts.Reconciliation;
using Meridian.Contracts.Workstation;

namespace Meridian.Strategies.Services;

public sealed partial class ReconciliationBreakAdjustmentService
{
    /// <summary>The link a case carries for the journal prepared from <paramref name="item"/>.</summary>
    public static string BuildPreparedJournalLink(ReconciliationBreakQueueItem item) =>
        BuildJournalLink(item.FundProfileId!, BuildDraftId(item.TenantId!, item.CompanyId!, item.BreakId));

    private static bool IsBankTransfer(ReconciliationBreakQueueItem item) =>
        item.StatementEvidence?.Match.BankActivity?.Classifications is [{ Category: "Transfer" }];

    // One bank transfer opens a case on each account. Both share one journal, which always belongs to the
    // sending case, so saving from either side (or from both at once) reaches the same draft.
    private async Task<ReconciliationBreakAdjustmentResult> PrepareTransferAsync(ReconciliationBreakQueueScope scope,
        ReconciliationBreakQueueItem item, PrepareReconciliationBreakAdjustmentRequest request, string actor,
        OperationsActionOriginDto actionOrigin, CancellationToken ct)
    {
        var fundProfileId = item.FundProfileId!.Trim();
        var tenantId = item.TenantId ?? scope.TenantId;
        var companyId = item.CompanyId ?? scope.CompanyId;
        var bookDrafts = await _drafts.ListAsync(fundProfileId, item.LedgerBookId, ct, tenantId, companyId).ConfigureAwait(false);
        var linked = (item.EvidenceLinks ?? []).Where(IsJournalLink).ToArray();
        var draft = bookDrafts.FirstOrDefault(entry => entry.BankMovement is { Counterpart: not null } movement &&
            (movement.Sides.Any(side => side.ReconciliationBreakId == item.BreakId) ||
                linked.Contains(BuildJournalLink(fundProfileId, entry.JournalEntryId), StringComparer.OrdinalIgnoreCase)));
        if (draft is null && linked.Length > 0)
            throw new ReconciliationBreakAdjustmentConflictException("The original adjusting journal is unavailable.");
        var alreadyExisted = draft is not null;
        if (draft is null)
            draft = await SaveTransferDraftAsync(scope, item, request, bookDrafts, fundProfileId, tenantId, companyId, actor, ct).ConfigureAwait(false);

        // The other case first: while this one stays unlinked, its form can finish a save that stopped here.
        var otherId = draft.BankMovement!.Sides.Select(side => side.ReconciliationBreakId).Single(id => id != item.BreakId);
        if (linked.Length == 0)
        {
            var other = await _breaks.GetByIdAsync(scope, otherId!, ct).ConfigureAwait(false)
                ?? throw new ReconciliationBreakAdjustmentConflictException(
                    $"Journal {draft.JournalEntryId:D} was prepared, but the other side of the transfer is no longer in the queue. Reload the case.");
            await LinkJournalAsync(scope, other, draft, request.Reason, actor, actionOrigin, ct).ConfigureAwait(false);
        }
        item = await LinkJournalAsync(scope, item, draft, request.Reason, actor, actionOrigin, ct).ConfigureAwait(false);
        return new(draft, item, alreadyExisted);
    }

    private async Task<ManualJournalEntryDraftDto> SaveTransferDraftAsync(ReconciliationBreakQueueScope scope, ReconciliationBreakQueueItem item,
        PrepareReconciliationBreakAdjustmentRequest request, IReadOnlyList<ManualJournalEntryDraftDto> bookDrafts,
        string fundProfileId, string tenantId, string companyId, string actor, CancellationToken ct)
    {
        if (item.Version != request.ExpectedVersion)
            throw new ReconciliationBreakAdjustmentConflictException(
                $"Break '{item.BreakId}' changed (version {item.Version}, expected {request.ExpectedVersion}); review it again before preparing an adjustment.");
        var currency = request.Currency.Trim().ToUpperInvariant();
        var (own, amount, counterpart, _) = await ConfirmBankProposalAsync(item, request, currency, ct).ConfigureAwait(false);

        // Read the other case through its own review. It must reach the same terms from its own side.
        const string changed = "The other side of this transfer changed after the proposal was shown. Reload the case and review the current proposal.";
        if (counterpart is null ||
            await _breaks.GetByIdAsync(scope, counterpart.BreakId, ct).ConfigureAwait(false) is not { } otherItem)
            throw new ReconciliationBreakAdjustmentConflictException(changed);
        var (otherProposal, otherBlocked, otherExternalId) = await _reviewBank!(otherItem, ct).ConfigureAwait(false);
        if (otherProposal is null || otherProposal.Fingerprint != own.ProposalFingerprint || otherProposal.Counterpart?.BreakId != item.BreakId)
            throw new ReconciliationBreakAdjustmentConflictException(otherBlocked ?? changed);

        own = own with { ReconciliationBreakId = item.BreakId };
        var other = BuildMovement(otherItem, otherProposal, otherExternalId) with { ReconciliationBreakId = otherItem.BreakId };
        var (sending, receiving) = own.SignedAmount.StartsWith('-') ? (own, other) : (other, own);
        var movement = sending with { Counterpart = receiving };
        var draftId = BuildDraftId(tenantId, companyId, sending.ReconciliationBreakId!);
        if (movement.FindDuplicate(bookDrafts, draftId) is { } recorded)
            throw new ReconciliationBreakAdjustmentConflictException(
                $"Journal {recorded.JournalEntryId:D} ({recorded.Status}) from an earlier case already records a side of this transfer. " +
                "Complete that journal, or submit and reject it, before preparing another.");
        if (bookDrafts.Any(entry => entry.JournalEntryId == draftId))
            throw new ReconciliationBreakAdjustmentConflictException("The sending case already has a different journal. Review that journal first.");

        var memo = $"Transfer {sending.ExternalTransactionId} to {receiving.ExternalTransactionId} for reconciliation breaks " +
            $"{sending.ReconciliationBreakId} and {receiving.ReconciliationBreakId}: {request.Reason.Trim()}";
        var entityId = string.IsNullOrWhiteSpace(request.EntityId) ? null : request.EntityId.Trim();
        var links = movement.Sides.Select(side => BuildBreakLink(side.ReconciliationBreakId!)).ToArray();
        ManualJournalEntryLineDto Line(string id, AccountingTemplateLineSideDto side, BankMovementJournalSource cash) =>
            new(id, side, amount, currency, cash.CashAccountPath, EntityId: entityId, Description: memo,
                EvidenceLink: BuildBreakLink(cash.ReconciliationBreakId!), LedgerAccountFinancialAccountId: cash.FinancialAccountId.ToString("D"));
        var idempotencyKey = "recon-break-adjustment|" + sending.ReconciliationBreakId;
        var prepared = new ManualJournalEntryDraftDto(
            JournalEntryId: draftId,
            Status: ManualJournalEntryStatusDto.Draft,
            FundProfileId: fundProfileId,
            LedgerBookId: item.LedgerBookId,
            AccountingBasis: AccountingBasisKindDto.Primary,
            AccountingDate: sending.BookingDate,
            PeriodId: request.PeriodId.Trim(),
            EntityId: entityId,
            FundNodeId: null,
            Currency: currency,
            Memo: memo,
            PreparedBy: actor,
            CreatedAtUtc: default,
            UpdatedAtUtc: default,
            Version: 0,
            Lines:
            [
                Line("adjustment-debit", AccountingTemplateLineSideDto.Debit, receiving),
                Line("adjustment-credit", AccountingTemplateLineSideDto.Credit, sending)
            ],
            EvidenceLinks: links,
            ValidationIssues: [],
            EntryType: ManualJournalEntryTypeDto.General,
            TreasuryContext: new TreasuryLedgerContextDto(EffectiveDate: sending.BookingDate, IdempotencyKey: idempotencyKey,
                SettlementReference: sending.ExternalTransactionId),
            TenantId: tenantId,
            CompanyId: companyId)
        {
            IsAdjustingEntry = true,
            ReconciliationBreakId = sending.ReconciliationBreakId,
            BankMovement = movement,
            DataProvenanceToken = item.DataProvenanceToken
        };
        return await _saveDraft(new SaveManualJournalEntryDraftRequest(prepared, actor, CorrelationId: idempotencyKey, EvidenceLinks: links,
            LedgerBookId: item.LedgerBookId, TenantId: tenantId, CompanyId: companyId), ct).ConfigureAwait(false);
    }

    private async Task<bool> IsReceivingCaseAsync(ReconciliationBreakQueueItem item, ManualJournalEntryDraftDto draft, CancellationToken ct) =>
        draft.BankMovement is { ReconciliationBreakId: { } sending, Counterpart.ReconciliationBreakId: { } receiving } &&
        draft.ReconciliationBreakId == sending && draft.JournalEntryId == BuildDraftId(item.TenantId!, item.CompanyId!, sending) &&
        await JournalBreakIdAsync(item, new(item.TenantId!, item.CompanyId!), ct, receiving).ConfigureAwait(false) == receiving;
}
