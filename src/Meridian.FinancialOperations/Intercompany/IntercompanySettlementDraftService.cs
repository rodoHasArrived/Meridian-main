using System.Globalization;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Storage.Ledger;

namespace Meridian.FinancialOperations.Intercompany;

/// <summary>
/// Pre-fills one ordinary journal-workbench draft per approved settlement side (ADR-039). The side's intercompany
/// receivable or payable is cleared against the instruction's offset account (cash, or a netting clearing account). The
/// intercompany leg carries the approved profile's exact agreement, mapping and transaction identities so the posting
/// authority accepts it and the balance schedule attributes it to the pair. A side is drafted only through its own book
/// and only while its confirmed posted balance is unchanged. This type only prepares drafts; the host saves them through
/// the ordinary journal workbench, and nothing is submitted, approved or posted here.
/// </summary>
public sealed class IntercompanySettlementDraftService(IntercompanySettlementService settlements,
    IntercompanyBalanceConfirmationService confirmations, ILedgerJournalStore journals, IIntercompanyAccountBindingStore bindings,
    IAccountingConfigurationService configuration, IManualJournalEntryDraftStore drafts, TimeProvider? time = null)
{
    /// <summary>The retry-stable idempotency prefix that marks a draft as prepared from a settlement instruction.</summary>
    public const string SourcePrefix = "intercompany-settlement:";

    private const string CorrectionPrefix = "intercompany-settlement-correction:";

    /// <summary>True for a journal prepared from a settlement, or a correction of one.</summary>
    public static bool IsSettlementKey(string? idempotencyKey)
        => idempotencyKey?.StartsWith(SourcePrefix, StringComparison.Ordinal) == true
            || idempotencyKey?.StartsWith(CorrectionPrefix, StringComparison.Ordinal) == true;

    /// <summary>The posting identity of a reversal or rebook; the posted settlement keeps its own.</summary>
    public static string CorrectionKey(Guid postedJournalEntryId, Guid correctionId)
        => $"{CorrectionPrefix}{postedJournalEntryId:D}:{correctionId:D}";

    private readonly TimeProvider _clock = time ?? TimeProvider.System;

    /// <summary>
    /// Returns the drafts to save for each requested side the caller's scope holds, with retained drafts flagged so they
    /// are never saved again, and each side not drafted with the reason. Without a party, a side held by another company
    /// is skipped; naming that side is refused.
    /// </summary>
    public async Task<(IReadOnlyList<(IntercompanyBalanceConfirmationPartyDto Party, ManualJournalEntryDraftDto Draft, bool AlreadyRetained)> Drafts,
        IReadOnlyList<string> Skipped)> PrepareAsync(string tenantId, string? companyId, string actor, Guid instructionId,
        CreateIntercompanySettlementDraftsRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(actor))
            throw new UnauthorizedAccessException("An authenticated preparer is required.");
        var instruction = await settlements.GetAsync(tenantId, companyId, instructionId, ct).ConfigureAwait(false)
            ?? throw new KeyNotFoundException("The settlement instruction is unavailable in this scope.");
        if (instruction.Status != IntercompanySettlementStatusDto.Approved)
            throw new InvalidOperationException("Settlement drafts are prepared only after both sides approve the settlement.");

        var parties = request.Party is { } named ? [named]
            : new[] { IntercompanyBalanceConfirmationPartyDto.PartyOne, IntercompanyBalanceConfirmationPartyDto.PartyTwo };
        var prepared = new List<(IntercompanyBalanceConfirmationPartyDto, ManualJournalEntryDraftDto, bool)>();
        var skipped = new List<string>();
        (string Digest, IntercompanyBalanceConfirmationSideDto PartyOne, IntercompanyBalanceConfirmationSideDto PartyTwo)? current = null;
        foreach (var party in parties)
        {
            var side = party == IntercompanyBalanceConfirmationPartyDto.PartyOne ? instruction.PartyOne : instruction.PartyTwo;
            var counterparty = party == IntercompanyBalanceConfirmationPartyDto.PartyOne ? instruction.PartyTwo.EntityId : instruction.PartyOne.EntityId;
            LedgerBookRecord book;
            try
            { book = await confirmations.RequireBookAsync(tenantId, companyId, side.LedgerBookId, ct).ConfigureAwait(false); }
            catch (UnauthorizedAccessException) when (request.Party is null)
            {
                skipped.Add($"{Label(party)}: the book belongs to another company, which prepares its own draft.");
                continue;
            }
            if (side.OffsetAccountNodeId is null)
            {
                skipped.Add($"{Label(party)}: the instruction names no offset account; prepare this side's journal in the workbench.");
                continue;
            }
            var draftId = DraftId(tenantId, instruction.InstructionId, party);
            var existing = await drafts.GetAsync(book.FundProfileId, draftId, ct, tenantId, companyId).ConfigureAwait(false);
            if (existing is not null)
            {
                if (existing.LedgerBookId != book.LedgerBookId || existing.TreasuryContext?.IdempotencyKey?.StartsWith(SourcePrefix, StringComparison.Ordinal) != true)
                    throw new InvalidOperationException("The deterministic settlement draft identity already retains a different journal.");
                // One draft per side per instruction; reviewer edits, decisions and posting are never overwritten.
                prepared.Add((party, existing, true));
                continue;
            }
            // Only this side's own posted balance is compared, so the other side posting its settlement first never
            // blocks this one; a restatement of this side's confirmed balance does.
            current ??= await confirmations.CurrentBalancesAsync(tenantId, companyId, instruction.AccountingArrangementId, instruction.AsOf, ct)
                .ConfigureAwait(false);
            var now = party == IntercompanyBalanceConfirmationPartyDto.PartyOne ? current.Value.PartyOne : current.Value.PartyTwo;
            if (!string.Equals(IntercompanySettlementRules.SideDigest(now), side.ConfirmedSideDigest, StringComparison.Ordinal))
                throw new InvalidOperationException($"{Label(party)}'s posted balance at {instruction.AsOf:yyyy-MM-dd} moved since it was confirmed. Reject the drafts and settle the confirmed current balance.");
            prepared.Add((party, await DraftAsync(tenantId, companyId, actor, instruction, party, side, counterparty, book, draftId, ct).ConfigureAwait(false), false));
        }
        return (prepared, skipped);
    }

    private async Task<ManualJournalEntryDraftDto> DraftAsync(string tenantId, string? companyId, string actor,
        IntercompanySettlementInstructionDto instruction, IntercompanyBalanceConfirmationPartyDto party, IntercompanySettlementSideDto side,
        Guid counterparty, LedgerBookRecord book,
        Guid draftId, CancellationToken ct)
    {
        var date = instruction.SettlementDate;
        var profile = await confirmations.EffectiveProfileAsync(tenantId, instruction.AccountingArrangementId, date, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"No approved accounting profile revision is in effect on {date:yyyy-MM-dd}.");
        if (profile.Currency != instruction.Currency || book.BaseCurrency != instruction.Currency)
            throw new InvalidOperationException("Cross-currency settlement is not supported; the book, agreement and settlement currency must agree.");
        var mapping = profile.PartyMappings.SingleOrDefault(item => item.EntityId == side.EntityId && item.LedgerBookId == book.LedgerBookId)
            ?? throw new InvalidOperationException("The approved profile does not map this side's book.");
        var periods = (await journals.ListPeriodsAsync(book.LedgerBookId, ct: ct).ConfigureAwait(false))
            .Where(item => item.Status == "Open" && item.StartDate <= date && date <= item.EndDate).ToArray();
        if (periods.Length != 1)
            throw new InvalidOperationException("Exactly one open period of this side's book must contain the settlement date; no date is moved automatically.");

        var workspace = await configuration.GetWorkspaceAsync(book.FundProfileId, book.LedgerBookId, ct, tenantId, companyId).ConfigureAwait(false);
        var node = side.Role == IntercompanyAccountRoleDto.Receivable ? mapping.ReceivableAccountNodeId : mapping.PayableAccountNodeId;
        var account = workspace.ChartOfAccounts.SingleOrDefault(item => item.NodeId == node && !item.IsArchived)
            ?? throw new InvalidOperationException("The mapped intercompany account is missing or archived.");
        var offset = workspace.ChartOfAccounts.SingleOrDefault(item => item.NodeId == side.OffsetAccountNodeId && !item.IsArchived)
            ?? throw new InvalidOperationException("The offset account is missing or archived.");
        if (offset.IntercompanyRole is not null || offset.NodeId == account.NodeId)
            throw new InvalidOperationException("The offset must be a non-intercompany account, such as cash or a netting clearing account.");
        var binding = (await bindings.ListAsync(book.LedgerBookId, date, ct: ct).ConfigureAwait(false))
            .SingleOrDefault(item => item.ChartAccountNodeId == account.NodeId && item.Role == side.Role && !item.IsArchived)
            ?? throw new InvalidOperationException("An exact account-role binding for the mapped intercompany account is required.");

        // The receivable side is paid: debit the offset, credit the receivable. The payable side pays: debit the payable,
        // credit the offset.
        var receivable = side.Role == IntercompanyAccountRoleDto.Receivable;
        var amount = instruction.Amount;
        var lines = new[]
        {
            new ManualJournalEntryLineDto("intercompany", receivable ? AccountingTemplateLineSideDto.Credit : AccountingTemplateLineSideDto.Debit,
                amount, book.BaseCurrency, account.Path, EntityId: side.EntityId.ToString("D"),
                Dimensions: new(EntityId: side.EntityId.ToString("D"), CounterpartyId: counterparty.ToString("D"),
                    FundId: book.FundProfileId, BookId: book.LedgerBookId.ToString("D"))
                {
                    ChartAccountNodeId = account.NodeId,
                    IntercompanyAgreementId = profile.CanonicalAgreementId,
                    IntercompanyAgreementVersion = profile.CanonicalAgreementVersion,
                    AccountingArrangementId = profile.ArrangementId.ToString("D"),
                    AccountingArrangementRevisionId = profile.RevisionId.ToString("D"),
                    AccountBindingRevisionId = binding.RevisionId.ToString("D"),
                    IntercompanyTransactionId = TransactionId(instruction.InstructionId, party)
                }) { TransactionCurrency = new(profile.Currency, amount, 1m) },
            new ManualJournalEntryLineDto("offset", receivable ? AccountingTemplateLineSideDto.Debit : AccountingTemplateLineSideDto.Credit,
                amount, book.BaseCurrency, offset.Path, EntityId: side.EntityId.ToString("D"),
                Dimensions: new(EntityId: side.EntityId.ToString("D"), FundId: book.FundProfileId, BookId: book.LedgerBookId.ToString("D"))
                { ChartAccountNodeId = offset.NodeId })
        };
        var memo = FormattableString.Invariant(
            $"Intercompany settlement of {amount} {instruction.Currency} confirmed at {instruction.AsOf:yyyy-MM-dd}, value {date:yyyy-MM-dd}");
        var links = new List<string>
        {
            $"intercompany-settlement:{instruction.InstructionId:D}/version:{instruction.Version.ToString(CultureInfo.InvariantCulture)}",
            $"intercompany-balance-confirmation:{instruction.ConfirmationId:D}/version:{instruction.ConfirmationVersion.ToString(CultureInfo.InvariantCulture)}",
            $"accounting-arrangement:{profile.ArrangementId:D}/revision:{profile.RevisionId:D}",
            $"intercompany-agreement:{profile.CanonicalAgreementId:D}/version:{profile.CanonicalAgreementVersion}"
        };
        if (instruction.NettingRunId is { } run)
            links.Add($"intercompany-netting-run:{run:D}");
        var now = _clock.GetUtcNow();
        return new ManualJournalEntryDraftDto(draftId, ManualJournalEntryStatusDto.Draft, book.FundProfileId, book.LedgerBookId,
            book.AccountingBasis, date, periods[0].PeriodId.ToString("D"), side.EntityId.ToString("D"), null,
            book.BaseCurrency, memo, actor, now, now, 1, lines, links, [],
            TreasuryContext: new(date, SourcePrefix + draftId.ToString("D")),
            TenantId: tenantId, CompanyId: companyId);
    }

    /// <summary>One settlement draft identity per instruction and side.</summary>
    public static Guid DraftId(string tenantId, Guid instructionId, IntercompanyBalanceConfirmationPartyDto party)
        => IntercompanySettlementRules.DraftId(tenantId, instructionId, party);

    /// <summary>The intercompany transaction identity a settlement draft's intercompany leg carries.</summary>
    public static string TransactionId(Guid instructionId, IntercompanyBalanceConfirmationPartyDto party)
        => FormattableString.Invariant($"{SourcePrefix}{instructionId:N}:{(party == IntercompanyBalanceConfirmationPartyDto.PartyOne ? 1 : 2)}");

    /// <summary>
    /// The instruction a settlement leg's transaction identity names, or null when the identity is not a settlement's.
    /// </summary>
    public static Guid? InstructionIdOf(string? transactionId)
        => transactionId?.StartsWith(SourcePrefix, StringComparison.Ordinal) == true
            && transactionId[SourcePrefix.Length..].Split(':') is [var id, _] && Guid.TryParseExact(id, "N", out var parsed) ? parsed : null;

    /// <summary>
    /// Cancels an instruction. An approved one is cancelled only when no side has a settlement journal in effect: each
    /// side was never drafted, has a rejected draft, or posted and then posted its exact reversal. Both sides are
    /// checked, whichever company holds them. The posting authority refuses a rejected draft that is resubmitted later.
    /// </summary>
    public async Task<IntercompanySettlementInstructionDto> CancelAsync(string tenantId, string? companyId, string actor, Guid instructionId,
        IntercompanySettlementActionRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var instruction = await settlements.GetAsync(tenantId, companyId, instructionId, ct).ConfigureAwait(false)
            ?? throw new KeyNotFoundException("The settlement instruction is unavailable in this scope.");
        var released = true;
        if (instruction.Status == IntercompanySettlementStatusDto.Approved)
            foreach (var (side, party, company) in new[]
            {
                (instruction.PartyOne, IntercompanyBalanceConfirmationPartyDto.PartyOne, instruction.PartyOneCompanyId ?? instruction.CompanyId),
                (instruction.PartyTwo, IntercompanyBalanceConfirmationPartyDto.PartyTwo, instruction.PartyTwoCompanyId ?? instruction.CompanyId)
            })
            {
                var book = await journals.GetLedgerBookAsync(side.LedgerBookId, ct).ConfigureAwait(false)
                    ?? throw new InvalidOperationException($"{Label(party)}'s ledger book is unavailable, so its settlement draft cannot be checked.");
                var draft = await drafts.GetAsync(book.FundProfileId, DraftId(tenantId, instructionId, party), ct, tenantId, company).ConfigureAwait(false);
                released &= draft is null or { Status: ManualJournalEntryStatusDto.Rejected }
                    || (draft.Status == ManualJournalEntryStatusDto.Reversed
                        && await IsReversalPostedAsync(side.LedgerBookId, draft.JournalEntryId, ct).ConfigureAwait(false));
            }
        return await settlements.ActAsync(tenantId, companyId, actor, instructionId, request, ct, released).ConfigureAwait(false);
    }

    // A draft reads Reversed as soon as its reversal is drafted, so the ledger decides whether the reversal took effect.
    private async Task<bool> IsReversalPostedAsync(Guid bookId, Guid journalEntryId, CancellationToken ct)
    {
        var original = (await journals.QueryAsync(new(LedgerBookId: bookId, JournalEntryId: journalEntryId), ct).ConfigureAwait(false)).SingleOrDefault();
        return original is not null
            && (await journals.QueryAsync(new(LedgerBookId: bookId, SourceJournalEntryId: journalEntryId), ct).ConfigureAwait(false))
                .Any(record => IntercompanyJournalCorrectionEvidence.IsExactInverse(record.Entry, original.Entry));
    }

    private static string Label(IntercompanyBalanceConfirmationPartyDto party)
        => party == IntercompanyBalanceConfirmationPartyDto.PartyOne ? "Party one" : "Party two";
}
