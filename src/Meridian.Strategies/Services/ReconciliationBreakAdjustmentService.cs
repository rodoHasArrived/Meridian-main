using System.Globalization;
using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Operations;
using Meridian.Contracts.Reconciliation;
using Meridian.Contracts.Workstation;

namespace Meridian.Strategies.Services;

/// <summary>A break or journal state that prevents preparing or relying on an adjustment.</summary>
public sealed class ReconciliationBreakAdjustmentConflictException(string message) : InvalidOperationException(message);

/// <summary>
/// Ties a reconciliation break to the adjusting journal that corrects it, in both directions: the
/// journal draft retains the break id, and the break retains an audited evidence link to the
/// journal. It prepares a draft only; submission, approval and posting stay with the manual
/// journal workbench, and resolving the break stays with casework.
/// </summary>
public sealed partial class ReconciliationBreakAdjustmentService
{
    /// <summary>Evidence-link scheme a break carries for each adjusting journal prepared from it.</summary>
    public const string JournalLinkScheme = "manual-journal://";

    /// <summary>Evidence-link scheme an adjusting journal carries for its break.</summary>
    public const string BreakLinkScheme = "reconciliation-break://";

    /// <summary>A typed comparison always takes precedence over a legacy aggregate variance.</summary>
    public static string? AdjustmentUnavailableReason(ReconciliationBreakQueueItem item)
    {
        if (item.StatementEvidence?.Match.BankActivity is not null)
            return "Review the supported bank journal proposal. A free-form adjustment cannot use a bank comparison.";
        if (string.IsNullOrWhiteSpace(item.FundProfileId) || item.LedgerBookId is null)
            return "A retained fund profile and ledger book are required.";
        if (item.StatementEvidence is { } evidence)
        {
            if (evidence.Match.Residuals.Where(row => row.Measure == evidence.Match.AmountMeasure).ToArray()
                    is not [var amount] || !TryAmount(amount.Residual, out var residual) || residual == 0m ||
                Math.Abs(residual) != Math.Abs(item.Variance) || !IsCurrency(amount.Unit))
                return "A single monetary residual in the comparison currency is required.";
        }
        else
        {
            var amounts = (item.Measures ?? []).Where(row => row.Kind == ReconciliationBreakMeasureKindDto.Value
                && row.UnavailableReason is null && row.Variance.HasValue).ToArray();
            if (amounts.Length > 0)
            {
                if (amounts.Length != 1 || !IsCurrency(amounts[0].Unit) || Math.Abs(amounts[0].Variance!.Value) != Math.Abs(item.Variance))
                    return "The value comparison must agree with the journal amount and identify one currency.";
            }
            else if (item.Category is not (ReconciliationBreakCategory.AmountMismatch or ReconciliationBreakCategory.CashMismatch)
                     || item.Measures is { Count: > 0 })
                return "A monetary comparison is required. A quantity or cost basis difference cannot supply a journal amount.";
        }
        return item.Variance == 0m ? "There is no nonzero adjustment amount." : null;
    }

    private static string? ComparisonCurrency(ReconciliationBreakQueueItem item) =>
        item.StatementEvidence is { } evidence
            ? evidence.Match.Residuals.FirstOrDefault(row => row.Measure == evidence.Match.AmountMeasure)?.Unit
            : item.Measures?.FirstOrDefault(row => row.Kind == ReconciliationBreakMeasureKindDto.Value && row.Variance.HasValue && row.UnavailableReason is null)?.Unit;

    private static bool IsCurrency(string? value) =>
        value is { Length: 3 } && value.All(char.IsAsciiLetterUpper);

    private static bool TryAmount(string text, out decimal amount) =>
        decimal.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out amount);

    private const string CommandSource = "reconciliation-break-adjustment";

    private readonly IReconciliationBreakQueueRepository _breaks;
    private readonly IManualJournalEntryDraftStore _drafts;
    private readonly Func<SaveManualJournalEntryDraftRequest, CancellationToken, Task<ManualJournalEntryDraftDto>> _saveDraft;
    private readonly Func<ReconciliationBreakQueueScope, ReconciliationCaseworkCommand, CancellationToken, Task<ReconciliationBreakQueueTransitionResult>> _applyCasework;
    private readonly Func<ReconciliationBreakQueueItem, CancellationToken, Task<(BankJournalProposal? Proposal, string? BlockedReason, string? ExternalAccountId)>>? _reviewBank;
    private readonly PrepareBankSettlement? _prepareSettlement;

    /// <param name="saveDraft">
    /// The workbench save that may state the server-retained break link. The host supplies its
    /// trusted automated-intake save; an ordinary client save would drop the link.
    /// </param>
    /// <param name="applyCasework">
    /// The host's authoritative casework path. Defaults to the break queue's own command handler.
    /// </param>
    /// <param name="reviewBank">
    /// Re-derives the bank journal proposal from current evidence. Bank cases cannot be drafted without it.
    /// </param>
    /// <param name="prepareSettlement">
    /// Supplies the posting terms of the open item a deposit or payment settles. Neither can be drafted without it.
    /// </param>
    public ReconciliationBreakAdjustmentService(
        IReconciliationBreakQueueRepository breaks,
        IManualJournalEntryDraftStore drafts,
        Func<SaveManualJournalEntryDraftRequest, CancellationToken, Task<ManualJournalEntryDraftDto>> saveDraft,
        Func<ReconciliationBreakQueueScope, ReconciliationCaseworkCommand, CancellationToken, Task<ReconciliationBreakQueueTransitionResult>>? applyCasework = null,
        Func<ReconciliationBreakQueueItem, CancellationToken, Task<(BankJournalProposal? Proposal, string? BlockedReason, string? ExternalAccountId)>>? reviewBank = null,
        PrepareBankSettlement? prepareSettlement = null)
    {
        _breaks = breaks ?? throw new ArgumentNullException(nameof(breaks));
        _drafts = drafts ?? throw new ArgumentNullException(nameof(drafts));
        _saveDraft = saveDraft ?? throw new ArgumentNullException(nameof(saveDraft));
        _applyCasework = applyCasework ?? ((scope, command, ct) => breaks.ApplyCaseworkCommandAsync(scope, command, ct));
        _reviewBank = reviewBank;
        _prepareSettlement = prepareSettlement;
    }

    public static string BuildJournalLink(string fundProfileId, Guid journalEntryId)
        => $"{JournalLinkScheme}{Uri.EscapeDataString(fundProfileId.Trim())}/{journalEntryId:D}";

    public static string BuildBreakLink(string breakId)
        => BreakLinkScheme + Uri.EscapeDataString(breakId.Trim());

    /// <summary>
    /// Prepares (or returns the already-prepared) adjusting journal draft for an open break and
    /// links the break to it. Idempotent per break: a repeat call returns the same draft.
    /// </summary>
    /// <exception cref="KeyNotFoundException">The break is not visible in the caller's scope.</exception>
    /// <exception cref="ReconciliationBreakAdjustmentConflictException">The break cannot take an adjustment in its current state.</exception>
    public async Task<ReconciliationBreakAdjustmentResult> PrepareAsync(
        ReconciliationBreakQueueScope scope,
        PrepareReconciliationBreakAdjustmentRequest request,
        string actor,
        OperationsActionOriginDto actionOrigin = OperationsActionOriginDto.HumanOperator,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.BreakId, nameof(request));
        if (string.IsNullOrWhiteSpace(request.Reason))
            throw new ArgumentException("A reason is required for an adjusting journal.", nameof(request));
        if (string.IsNullOrWhiteSpace(request.PeriodId) || string.IsNullOrWhiteSpace(request.Currency))
            throw new ArgumentException("Accounting period and currency are required.", nameof(request));
        if (string.IsNullOrWhiteSpace(request.DebitAccountPath) || string.IsNullOrWhiteSpace(request.CreditAccountPath))
            throw new ArgumentException("Debit and credit account paths are required.", nameof(request));
        // Two bank accounts can share one chart account, so only a reviewed bank proposal may name it twice.
        if (string.IsNullOrWhiteSpace(request.ProposalFingerprint) &&
            string.Equals(request.DebitAccountPath.Trim(), request.CreditAccountPath.Trim(), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Debit and credit accounts must differ.", nameof(request));

        var item = await _breaks.GetByIdAsync(scope, request.BreakId, ct).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"Reconciliation break '{request.BreakId}' was not found.");
        if (item.Status is not (ReconciliationBreakQueueStatus.Open or ReconciliationBreakQueueStatus.InReview))
            throw new ReconciliationBreakAdjustmentConflictException(
                $"Break '{item.BreakId}' is {item.Status}; only an open or in-review break can take an adjusting journal.");
        if (string.IsNullOrWhiteSpace(item.FundProfileId) || item.LedgerBookId is not { } ledgerBookId)
            throw new ReconciliationBreakAdjustmentConflictException(
                $"Break '{item.BreakId}' does not retain a fund profile and ledger book, so no journal can be bound to it.");

        if (!string.IsNullOrWhiteSpace(request.ProposalFingerprint) && IsBankTransfer(item))
            return await PrepareTransferAsync(scope, item, request, actor, actionOrigin, ct).ConfigureAwait(false);

        // A missing bank movement has no residual, so its amount comes only from the re-derived proposal.
        var isBankProposal = !string.IsNullOrWhiteSpace(request.ProposalFingerprint);
        var amount = request.Amount ?? Math.Abs(item.Variance);
        if (amount <= 0m && !isBankProposal)
            throw new ArgumentException("The adjustment amount must be positive; this break has no variance to default to.", nameof(request));

        var fundProfileId = item.FundProfileId.Trim();
        var tenantId = item.TenantId ?? scope.TenantId;
        var companyId = item.CompanyId ?? scope.CompanyId;
        var boundId = await JournalBreakIdAsync(item, scope, ct).ConfigureAwait(false);
        var draftId = BuildDraftId(tenantId, companyId, boundId);
        var idempotencyKey = "recon-break-adjustment|" + item.BreakId;
        var breakLink = BuildBreakLink(item.BreakId);

        var draft = await _drafts.GetAsync(fundProfileId, draftId, ct, tenantId, companyId).ConfigureAwait(false);
        if (draft is null && boundId != item.BreakId)
            throw new ReconciliationBreakAdjustmentConflictException("The original adjusting journal is unavailable.");
        var alreadyExisted = draft is not null && !CanRelink(draft, request);
        if (draft is not null)
        {
            if (!string.Equals(draft.ReconciliationBreakId, boundId, StringComparison.Ordinal) ||
                draft.LedgerBookId != ledgerBookId)
                throw new ReconciliationBreakAdjustmentConflictException(
                    "The retained adjusting journal identity belongs to another break or ledger book.");
            if (alreadyExisted)
                RequireSameSettlement(draft, request);
        }
        if (!alreadyExisted)
        {
            if (item.Version != request.ExpectedVersion)
                throw new ReconciliationBreakAdjustmentConflictException(
                    $"Break '{item.BreakId}' changed (version {item.Version}, expected {request.ExpectedVersion}); review it again before preparing an adjustment.");

            var currency = request.Currency.Trim().ToUpperInvariant();
            BankMovementJournalSource? movement = null;
            BankSettlementOption? settlement = null;
            var memo = $"Adjustment for reconciliation break {item.BreakId}: {request.Reason.Trim()}";
            if (isBankProposal)
            {
                (movement, amount, _, settlement) = await ConfirmBankProposalAsync(WithoutJournalLink(item), request, currency, ct).ConfigureAwait(false);
                var bookDrafts = await _drafts.ListAsync(fundProfileId, ledgerBookId, ct, tenantId, companyId).ConfigureAwait(false);
                if (movement.FindDuplicate(bookDrafts, draftId) is { } recorded)
                    throw new ReconciliationBreakAdjustmentConflictException(
                        $"Journal {recorded.JournalEntryId:D} ({recorded.Status}) from an earlier case already records bank transaction " +
                        $"{movement.ExternalTransactionId}. Complete that journal, or submit and reject it, before preparing another.");
                memo = $"Bank transaction {movement.ExternalTransactionId} for reconciliation break {item.BreakId}: {request.Reason.Trim()}";
            }
            else
            {
                if (AdjustmentUnavailableReason(item) is { } unavailable)
                    throw new ReconciliationBreakAdjustmentConflictException(unavailable);
                var retainedCurrency = ComparisonCurrency(item);
                if (!IsCurrency(currency) || retainedCurrency is not null && currency != retainedCurrency)
                    throw new ReconciliationBreakAdjustmentConflictException("Select the currency of the retained monetary comparison.");
                if (item.AccountingPeriodId is { Length: > 0 } period && !string.Equals(period, request.PeriodId.Trim(), StringComparison.OrdinalIgnoreCase)
                    || item.AsOfDate is { } date && request.AccountingDate != date)
                    throw new ReconciliationBreakAdjustmentConflictException("Review the case accounting date and period before preparing an adjustment.");
            }

            // The bank's own cash leg carries its account, or that account's comparison cannot see the posting.
            // The other line can use the same chart account when it is also cash, so the bank's side decides.
            string? CashAccount(AccountingTemplateLineSideDto side) => movement is not null &&
                side == (movement.SignedAmount.StartsWith('-') ? AccountingTemplateLineSideDto.Credit : AccountingTemplateLineSideDto.Debit)
                ? movement.FinancialAccountId.ToString("D") : null;
            var entityId = string.IsNullOrWhiteSpace(request.EntityId) ? null : request.EntityId.Trim();
            var prepared = new ManualJournalEntryDraftDto(
                JournalEntryId: draftId,
                Status: ManualJournalEntryStatusDto.Draft,
                FundProfileId: fundProfileId,
                LedgerBookId: ledgerBookId,
                AccountingBasis: AccountingBasisKindDto.Primary,
                AccountingDate: request.AccountingDate,
                PeriodId: request.PeriodId.Trim(),
                EntityId: entityId,
                FundNodeId: null,
                Currency: currency,
                Memo: memo,
                PreparedBy: actor,
                CreatedAtUtc: default,
                UpdatedAtUtc: default,
                Version: draft?.Version ?? 0,
                Lines:
                [
                    new ManualJournalEntryLineDto(
                        "adjustment-debit", AccountingTemplateLineSideDto.Debit, amount, currency,
                        request.DebitAccountPath.Trim(), EntityId: entityId, Description: memo, EvidenceLink: breakLink,
                        LedgerAccountFinancialAccountId: CashAccount(AccountingTemplateLineSideDto.Debit)),
                    new ManualJournalEntryLineDto(
                        "adjustment-credit", AccountingTemplateLineSideDto.Credit, amount, currency,
                        request.CreditAccountPath.Trim(), EntityId: entityId, Description: memo, EvidenceLink: breakLink,
                        LedgerAccountFinancialAccountId: CashAccount(AccountingTemplateLineSideDto.Credit))
                ],
                EvidenceLinks: [breakLink],
                ValidationIssues: [],
                EntryType: ManualJournalEntryTypeDto.General,
                TreasuryContext: new TreasuryLedgerContextDto(
                    EffectiveDate: request.AccountingDate,
                    IdempotencyKey: idempotencyKey,
                    SettlementReference: movement?.ExternalTransactionId ?? "reconciliation-break:" + item.BreakId),
                TenantId: tenantId,
                CompanyId: companyId)
            {
                IsAdjustingEntry = true,
                ReconciliationBreakId = boundId,
                BankMovement = movement,
                DataProvenanceToken = item.DataProvenanceToken
            };
            if (settlement is not null)
                prepared = await ApplySettlementAsync(prepared, item, settlement, movement!, actor, ct).ConfigureAwait(false);
            var save = new SaveManualJournalEntryDraftRequest(
                prepared, actor, CorrelationId: idempotencyKey, EvidenceLinks: [breakLink],
                LedgerBookId: ledgerBookId, TenantId: tenantId, CompanyId: companyId);
            if (draft is not null)
                item = await RecordRelinkAsync(scope, item, draft, request, actor, actionOrigin, ct).ConfigureAwait(false);
            draft = await _saveDraft(save, ct).ConfigureAwait(false);
        }

        item = await LinkJournalAsync(scope, item, draft!, request.Reason, actor, actionOrigin, ct).ConfigureAwait(false);
        return new ReconciliationBreakAdjustmentResult(draft!, item, alreadyExisted);
    }

    private async Task<ReconciliationBreakQueueItem> LinkJournalAsync(ReconciliationBreakQueueScope scope, ReconciliationBreakQueueItem item,
        ManualJournalEntryDraftDto draft, string reason, string actor, OperationsActionOriginDto actionOrigin, CancellationToken ct)
    {
        // Link second: a failure here leaves a draft that names its break, and a repeat call
        // completes the link without creating another journal.
        var journalLink = BuildJournalLink(item.FundProfileId!, draft.JournalEntryId);
        if (!(item.EvidenceLinks ?? []).Contains(journalLink, StringComparer.OrdinalIgnoreCase))
        {
            // Both cases of a transfer link to one journal, and each link is its own command.
            var side = draft.BankMovement?.Counterpart?.ReconciliationBreakId == item.BreakId ? ":receiving" : "";
            var command = new ReconciliationCaseworkCommand(
                item.BreakId,
                ReconciliationCaseworkAction.LinkEvidence,
                actor,
                CommandId: "break-adjustment-link:" + draft.JournalEntryId.ToString("N") + side,
                CorrelationId: "recon-break-adjustment|" + item.BreakId,
                Source: CommandSource,
                ExpectedVersion: item.Version,
                Reason: reason.Trim(),
                Note: $"Adjusting journal {draft.JournalEntryId:D} prepared for this break.",
                EvidenceLinks: [journalLink],
                ActionOrigin: actionOrigin);
            var transition = await _applyCasework(scope, command, ct).ConfigureAwait(false);
            if (transition.Status != ReconciliationBreakQueueTransitionStatus.Success || transition.Item is null)
                throw new ReconciliationBreakAdjustmentConflictException(
                    $"Adjusting journal {draft.JournalEntryId:D} was prepared, but linking it to break '{item.BreakId}' failed: " +
                    $"{transition.Error ?? transition.Status.ToString()}. Retry to complete the link.");
            item = transition.Item;
        }

        return item;
    }

    // The operator approved specific terms. Re-derive them now and refuse anything else: the browser
    // confirms a proposal, it never supplies the amount, dates or cash side.
    private async Task<(BankMovementJournalSource Movement, decimal Amount, BankTransferCounterpart? Counterpart, BankSettlementOption? Settlement)> ConfirmBankProposalAsync(
        ReconciliationBreakQueueItem item, PrepareReconciliationBreakAdjustmentRequest request, string currency, CancellationToken ct)
    {
        if (_reviewBank is null)
            throw new ReconciliationBreakAdjustmentConflictException("Bank evidence review is unavailable. Refresh the case before preparing an adjustment.");
        var (proposal, blocked, externalAccountId) = await _reviewBank(item, ct).ConfigureAwait(false);
        if (proposal is null)
            throw new ReconciliationBreakAdjustmentConflictException(blocked ?? "This case has no supported bank journal proposal.");
        if (!string.Equals(proposal.Fingerprint, request.ProposalFingerprint?.Trim(), StringComparison.Ordinal))
            throw new ReconciliationBreakAdjustmentConflictException(
                "The bank evidence or chart of accounts changed after this proposal was shown. Reload the case and review the current proposal.");

        var debitsCash = proposal.CashSide == AccountingTemplateLineSideDto.Debit;
        var (cash, offset) = debitsCash
            ? (request.DebitAccountPath.Trim(), request.CreditAccountPath.Trim())
            : (request.CreditAccountPath.Trim(), request.DebitAccountPath.Trim());
        if (!TryAmount(proposal.Amount, out var amount) || amount <= 0m || request.Amount is { } stated && stated != amount ||
            cash != proposal.CashAccountPath || !proposal.OffsetAccountPaths.Contains(offset, StringComparer.Ordinal) ||
            request.AccountingDate != proposal.AccountingDate || currency != proposal.Currency ||
            !string.Equals(request.PeriodId.Trim(), item.AccountingPeriodId, StringComparison.OrdinalIgnoreCase) ||
            item.StatementEvidence?.Match is not { SourceAllocations: [var source], BankActivity: not null } ||
            string.IsNullOrWhiteSpace(source.ExternalTransactionId) || string.IsNullOrWhiteSpace(source.TransactionType))
            throw new ReconciliationBreakAdjustmentConflictException(
                "The journal must use the proposed bank terms and one of its eligible offset accounts.");

        return (BuildMovement(item, proposal, externalAccountId), amount, proposal.Counterpart,
            RequireSettlement(proposal, request.SettlementId, offset));
    }

    private static BankMovementJournalSource BuildMovement(ReconciliationBreakQueueItem item, BankJournalProposal proposal, string? externalAccountId)
    {
        var (source, bank) = (item.StatementEvidence!.Match.SourceAllocations[0], item.StatementEvidence.Match.BankActivity!);
        return new BankMovementJournalSource(proposal.Fingerprint, proposal.StatementLineId, proposal.BankLineId, bank.AccountId,
            source.ExternalTransactionId!, source.TransactionType!, proposal.AccountingDate, source.SettlementDate ?? proposal.AccountingDate,
            proposal.CashSide == AccountingTemplateLineSideDto.Debit ? proposal.Amount : "-" + proposal.Amount, proposal.Currency, proposal.CashAccountPath)
        { ExternalAccountId = string.IsNullOrWhiteSpace(externalAccountId) ? null : externalAccountId.Trim() };
    }

    /// <summary>
    /// Returns why a break cannot be resolved or signed off yet: it has a linked adjusting journal
    /// that is still on its way to the ledger. Null when nothing blocks. A rejected, reversed or
    /// rebooked adjustment does not block; the break is then resolved on its own merits.
    /// </summary>
    public async Task<string?> GetResolutionBlockerAsync(ReconciliationBreakQueueItem item, CancellationToken ct = default)
    {
        return (await ReviewAsync(item, ct).ConfigureAwait(false))?.BlockedReason;
    }

    public static bool IsLedgerAdjustment(string? code)
        => string.Equals(code, "LedgerAdjusted", StringComparison.OrdinalIgnoreCase)
            || string.Equals(code, "AccrualAdjusted", StringComparison.OrdinalIgnoreCase);

    public static bool HasJournalLink(ReconciliationBreakQueueItem item)
        => (item.EvidenceLinks ?? []).Any(IsJournalLink);

    private static bool IsJournalLink(string value)
        => value.StartsWith(JournalLinkScheme, StringComparison.OrdinalIgnoreCase);

    // A re-key leaves the journal's immutable backlink intact. Trust only a link already
    // present on the same case in the scoped queue's migration history.
    private async Task<string> JournalBreakIdAsync(ReconciliationBreakQueueItem item, ReconciliationBreakQueueScope scope,
        CancellationToken ct, string? receivingBreakId = null)
    {
        var links = (item.EvidenceLinks ?? []).Where(IsJournalLink).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (links.Length != 1 || string.IsNullOrWhiteSpace(item.FundProfileId))
            return item.BreakId;

        // The receiving case of a transfer does not name the journal, so the journal names the case.
        bool Matches(string id) => receivingBreakId is not null ? id == receivingBreakId : string.Equals(links[0], BuildJournalLink(item.FundProfileId,
            BuildDraftId(scope.TenantId, scope.CompanyId, id)), StringComparison.OrdinalIgnoreCase);
        if (Matches(item.BreakId))
            return item.BreakId;

        var history = await _breaks.GetAuditHistoryAsync(scope, item.BreakId, ct).ConfigureAwait(false);
        var current = item.BreakId;
        foreach (var entry in history.OrderByDescending(entry => entry.Sequence))
        {
            if (entry.EventType != "BreakIdMigrated" || entry.BreakId != current || entry.BeforePayload is null)
                continue;
            using var payload = JsonDocument.Parse(entry.BeforePayload);
            if (!payload.RootElement.TryGetProperty("breakId", out var prior) || prior.GetString() is not { } previous ||
                !payload.RootElement.TryGetProperty("evidenceLinks", out var evidence) || evidence.ValueKind != JsonValueKind.Array ||
                !evidence.EnumerateArray().Any(link => string.Equals(link.GetString(), links[0], StringComparison.OrdinalIgnoreCase)))
                break;
            if (Matches(previous))
                return previous;
            current = previous;
        }
        return item.BreakId;
    }

    /// <summary>Re-read the one retained journal for this case. A pasted reference is never proof of a posting.</summary>
    public async Task<ReconciliationAdjustmentReview?> ReviewAsync(ReconciliationBreakQueueItem item, CancellationToken ct = default, bool requirePosting = false)
    {
        ArgumentNullException.ThrowIfNull(item);
        var links = (item.EvidenceLinks ?? []).Where(IsJournalLink).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (links.Length == 0)
            return null;

        static ReconciliationAdjustmentReview Invalid(string reason) => new(Guid.Empty, "Unavailable", null, [], null, "", reason);
        var parts = links[0][JournalLinkScheme.Length..].Split('/', 2);
        if (links.Length != 1 || parts.Length != 2 || !Guid.TryParseExact(parts[1], "D", out var id))
            return Invalid($"Break '{item.BreakId}' retains an ambiguous or unreadable adjusting-journal link.");

        if (string.IsNullOrWhiteSpace(item.FundProfileId) || item.LedgerBookId is null ||
            string.IsNullOrWhiteSpace(item.TenantId) || string.IsNullOrWhiteSpace(item.CompanyId) ||
            !string.Equals(links[0], BuildJournalLink(item.FundProfileId, id), StringComparison.OrdinalIgnoreCase))
            return Invalid("The adjusting journal does not match the retained case scope.");

        var draft = await _drafts.GetAsync(item.FundProfileId, id, ct, item.TenantId, item.CompanyId).ConfigureAwait(false);
        if (draft is null)
            return Invalid($"Adjusting journal {id:D} linked to break '{item.BreakId}' could not be found.");
        var boundId = await JournalBreakIdAsync(item, new(item.TenantId, item.CompanyId), ct).ConfigureAwait(false);
        var owned = draft.ReconciliationBreakId == boundId && id == BuildDraftId(item.TenantId, item.CompanyId, boundId)
            || await IsReceivingCaseAsync(item, draft, ct).ConfigureAwait(false);
        if (draft.JournalEntryId != id || !owned || draft.LedgerBookId != item.LedgerBookId
            || !string.Equals(draft.FundProfileId, item.FundProfileId, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(draft.TenantId, item.TenantId, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(draft.CompanyId, item.CompanyId, StringComparison.OrdinalIgnoreCase))
            return Invalid("The retained journal does not belong to this case and ledger book.");

        var blocked = draft.Status is not (ManualJournalEntryStatusDto.Posted or ManualJournalEntryStatusDto.CloseLocked
            or ManualJournalEntryStatusDto.Reversed or ManualJournalEntryStatusDto.Rebooked or ManualJournalEntryStatusDto.Rejected)
            ? $"Adjusting journal {id:D} for break '{item.BreakId}' is {draft.Status}; post it or reject it before resolving the break."
            : null;
        var projected = ProjectCashResidual(item, draft);
        if (requirePosting && blocked is null)
        {
            // Drafts can be edited before posting. Verify what actually posted at Resolve and SignOff.
            if (draft.Status is not (ManualJournalEntryStatusDto.Posted or ManualJournalEntryStatusDto.CloseLocked))
                blocked = "The linked journal has no current posting. Choose a resolution supported by the retained evidence.";
            else if (draft.BankMovement is { } movement)
                // A bank entry is dated when the bank booked it, not at the statement date.
                blocked = item.AccountingPeriodId != draft.PeriodId
                    ? "The posted journal differs from the case period." : movement.FindDifference(draft);
            else if (item.AccountingPeriodId is { Length: > 0 } period && period != draft.PeriodId ||
                     item.AsOfDate is { } date && date != draft.AccountingDate ||
                     ComparisonCurrency(item) is { } currency && currency != draft.Currency ||
                     draft.Lines.Any(line => line.Currency != draft.Currency))
                blocked = "The posted journal differs from the case date, period or currency.";
            else
                blocked = projected switch
                {
                    0m => null,
                    not null => "The posted adjustment leaves a cash difference. Reconcile the balance before claiming a correction.",
                    null when RequiresCashEvidence(item) => "The posted journal's cash effect cannot be verified for this case.",
                    _ => MatchesAmount(draft, Math.Abs(item.Variance))
                        ? null : "The posted journal amount does not agree with the case difference."
                };
        }
        return new(id, draft.Status.ToString(), draft.PeriodId, draft.Lines.Select(line =>
            new ReconciliationAdjustmentLine(line.Side.ToString(), line.AccountPath, line.Amount.ToString(CultureInfo.InvariantCulture), line.Currency)).ToArray(),
            projected?.ToString(CultureInfo.InvariantCulture), draft.Currency, blocked)
        {
            TransferBreakId = draft.BankMovement is { Counterpart: { } receiving } sending
                ? draft.ReconciliationBreakId == boundId ? receiving.ReconciliationBreakId : sending.ReconciliationBreakId : null
        };
    }

    // The retained comparison determines the proof required, even if the posted lines cannot be projected.
    private static bool RequiresCashEvidence(ReconciliationBreakQueueItem item) =>
        item.Category == ReconciliationBreakCategory.CashMismatch ||
        item.StatementEvidence?.Match is { } match &&
        (match.AmountMeasure == "Cash balance" || match.Residuals.Any(row => row.Measure == "Cash balance"));

    private static bool MatchesAmount(ManualJournalEntryDraftDto draft, decimal amount)
    {
        try
        {
            return amount > 0m && draft.Lines.Where(line => line.Side == AccountingTemplateLineSideDto.Debit).Sum(line => line.Amount) == amount
                && draft.Lines.Where(line => line.Side == AccountingTemplateLineSideDto.Credit).Sum(line => line.Amount) == amount;
        }
        catch (OverflowException)
        {
            return false;
        }
    }

    // Project only a supported cash comparison against a single identifiable cash leg.
    // Other currencies, unspecified sides, and amount-only breaks still show the exact journal lines.
    private static decimal? ProjectCashResidual(ReconciliationBreakQueueItem item, ManualJournalEntryDraftDto draft)
    {
        if (draft.Status is ManualJournalEntryStatusDto.Rejected or ManualJournalEntryStatusDto.Reversed or ManualJournalEntryStatusDto.Rebooked)
            return null;
        if (draft.BankMovement is { } movement)
            return item.AccountingPeriodId == draft.PeriodId && movement.FindDifference(draft) is null ? 0m : null;
        if (item.AccountingPeriodId != draft.PeriodId || item.AsOfDate != draft.AccountingDate
            || draft.Lines.Any(line => line.Currency != draft.Currency))
            return null;
        decimal variance;
        if (item.StatementEvidence is { } evidence)
        {
            if (evidence.Match.Residuals is not [{ Measure: "Cash balance" } residual] || residual.Unit != draft.Currency ||
                !TryAmount(residual.Residual, out variance))
                return null;
        }
        else if (item.Category == ReconciliationBreakCategory.CashMismatch &&
                 string.Equals(item.SourceType, "statement", StringComparison.OrdinalIgnoreCase) &&
                 item.Measures?.Where(m => m.Kind == ReconciliationBreakMeasureKindDto.Value).ToArray()
                     is [{ Variance: { } signed, UnavailableReason: null } measure] && measure.Unit == draft.Currency)
        {
            var basis = (measure with { ComparisonBasis = null }).WithComparisonBasis(statement: true).ComparisonBasis;
            if (basis is null)
                return null;
            variance = basis == "Statement minus ledger" ? signed : -signed;
        }
        else
            return null;
        // Chart lookup ignores case. A differently cased second cash leg still makes the projection ambiguous.
        var cash = draft.Lines.Where(line =>
        {
            var path = line.AccountPath.Replace('/', ':');
            return path.Equals("Assets:Cash", StringComparison.OrdinalIgnoreCase)
                || path.StartsWith("Assets:Cash:", StringComparison.OrdinalIgnoreCase);
        }).ToArray();
        if (cash is not [var leg] || leg.Side is not (AccountingTemplateLineSideDto.Debit or AccountingTemplateLineSideDto.Credit)
            || leg.AccountPath.Replace('/', ':') != "Assets:Cash"
            || !string.IsNullOrWhiteSpace(leg.LedgerAccountFinancialAccountId) || !string.IsNullOrWhiteSpace(leg.LedgerAccountSymbol))
            return null;
        try
        {
            return variance - (leg.Side == AccountingTemplateLineSideDto.Debit ? leg.Amount : -leg.Amount);
        }
        catch (OverflowException)
        {
            return null;
        }
    }

    private static Guid BuildDraftId(string tenantId, string companyId, string breakId)
    {
        var seed = $"reconciliation-break-adjustment|tenant={tenantId.Trim().ToLowerInvariant()}|company={companyId.Trim().ToLowerInvariant()}|break={breakId.Trim()}";
        return new Guid(Sha256Digest.ComputeBytesUtf8(seed).AsSpan(0, 16));
    }
}
