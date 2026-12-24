using System.Globalization;
using System.Text;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Ledger;

namespace Meridian.FinancialOperations.Intercompany;

/// <summary>
/// Pure transitions for intercompany settlement instructions, netting permissions and netting runs (ADR-039). Every step
/// is checked against the exact retained version. Nothing here reads a store, prepares or posts a journal.
/// </summary>
public static class IntercompanySettlementRules
{
    public const int MaximumReasonLength = 500;

    /// <summary>The finding code reported while an approved settlement awaits a fresh confirmation of the settled balances.</summary>
    public const string SettledAwaitingConfirmationCode = "SettledAwaitingConfirmation";

    /// <summary>
    /// Pins one side's confirmed posted balance: its book, currencies, signed balances and contributing journals. A
    /// posting to that side's book changes the digest; a posting to the other side's book does not.
    /// </summary>
    public static string SideDigest(IntercompanyBalanceConfirmationSideDto side)
    {
        ArgumentNullException.ThrowIfNull(side);
        return Sha256Digest.ComputeUtf8(new StringBuilder("intercompany-settlement-side-v1|")
            .Append(side.EntityId.ToString("D")).Append('|').Append(side.LedgerBookId.ToString("D")).Append('|')
            .Append(side.TransactionCurrency).Append(':').Append(side.TransactionSignedBalance.ToString(CultureInfo.InvariantCulture)).Append('|')
            .Append(side.FunctionalCurrency).Append(':').Append(side.FunctionalSignedBalance.ToString(CultureInfo.InvariantCulture)).Append('|')
            .Append(string.Join(',', side.JournalEntryIds.Order().Select(id => id.ToString("D")))).ToString());
    }

    /// <summary>
    /// Builds a proposed instruction that settles part or all of a confirmed balance. Refused unless the confirmation is
    /// fully confirmed at the version and digest the operator saw, today's posted balances still match it, the settlement
    /// is in the agreement's own currency, at least one side names an offset account (so its journal can be recognised once
    /// posted), and the profile's outstanding instructions leave room for the amount. An instruction pinned to any
    /// confirmation of the profile is outstanding until its journals are part of the confirmed balance.
    /// </summary>
    public static IntercompanySettlementInstructionDto Propose(IntercompanyBalanceConfirmationDto confirmation, string currentDigest,
        ProposeIntercompanySettlementRequest request, IReadOnlyList<IntercompanySettlementInstructionDto> profileInstructions, Guid instructionId,
        string tenantId, string? companyId, string actor, DateTimeOffset at, Guid? nettingRunId = null)
    {
        ArgumentNullException.ThrowIfNull(confirmation);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        if (request.RequestId == Guid.Empty)
            throw new ArgumentException("A settlement request identity is required.");
        if (request.Amount <= 0m)
            throw new ArgumentException("State a positive settlement amount.");
        if (confirmation.Status != IntercompanyBalanceConfirmationStatusDto.Confirmed)
            throw new InvalidOperationException("Only a balance both sides confirmed can be settled.");
        if (request.ExpectedConfirmationVersion != confirmation.Version
            || !string.Equals(request.ExpectedBalanceDigest, confirmation.BalanceDigest, StringComparison.Ordinal))
            throw new InvalidOperationException("The confirmation changed since it was shown. Reload it before proposing a settlement.");
        if (!string.Equals(currentDigest, confirmation.BalanceDigest, StringComparison.Ordinal))
            throw new InvalidOperationException("Posted balances moved since they were confirmed. Propose and confirm the current balances before settling.");
        var currency = request.Currency?.Trim().ToUpperInvariant() ?? string.Empty;
        var agreementCurrency = confirmation.PartyOne.TransactionCurrency;
        if (currency != agreementCurrency || confirmation.PartyOne.FunctionalCurrency != agreementCurrency
            || confirmation.PartyTwo.FunctionalCurrency != agreementCurrency)
            throw new InvalidOperationException(FormattableString.Invariant(
                $"Cross-currency settlement is not supported: settle in {agreementCurrency}, the agreement's transaction currency, between books kept in {agreementCurrency}."));
        if (request.SettlementDate < confirmation.AsOf)
            throw new ArgumentException("A settlement date cannot precede the confirmed as-of date.");
        var confirmed = Math.Abs(confirmation.PartyOne.TransactionSignedBalance);
        if (confirmed == 0m)
            throw new InvalidOperationException("The confirmed balance is zero; there is nothing to settle.");
        if (string.IsNullOrWhiteSpace(request.PartyOneOffsetAccountNodeId) && string.IsNullOrWhiteSpace(request.PartyTwoOffsetAccountNodeId))
            throw new ArgumentException("Name an offset account for at least one side; without one the settlement cannot be recognised in posted balances.");
        var committed = Outstanding(confirmation, profileInstructions, instructionId).Sum(item => item.Amount);
        if (committed + request.Amount > confirmed)
            throw new InvalidOperationException(FormattableString.Invariant(
                $"This profile's outstanding settlements would exceed the confirmed balance of {confirmed} {currency}; at most {Math.Max(confirmed - committed, 0m)} remains."));

        var reason = Optional(request.Reason, "A reason");
        var proposal = new IntercompanySettlementEventDto(Guid.NewGuid(), request.RequestId, IntercompanySettlementActionDto.Propose, null,
            actor, at, reason);
        return new(instructionId, tenantId, companyId, confirmation.AccountingArrangementId, confirmation.IntercompanyAgreementId,
            confirmation.ConfirmationId, confirmation.Version, confirmation.BalanceDigest, confirmation.AsOf, request.SettlementDate,
            currency, request.Amount, confirmed, Side(confirmation.PartyOne, request.PartyOneOffsetAccountNodeId),
            Side(confirmation.PartyTwo, request.PartyTwoOffsetAccountNodeId), 1, IntercompanySettlementStatusDto.Proposed, [proposal])
        {
            PartyOneCompanyId = confirmation.IsCrossCompany ? confirmation.PartyOneCompanyId : null,
            PartyTwoCompanyId = confirmation.IsCrossCompany ? confirmation.PartyTwoCompanyId : null,
            NettingRunId = nettingRunId
        };
    }

    /// <summary>
    /// The profile's active instructions whose settlement is not yet part of <paramref name="confirmation"/>'s balance,
    /// whatever confirmation they were pinned to. They still have to come out of that balance.
    /// </summary>
    public static IReadOnlyList<IntercompanySettlementInstructionDto> Outstanding(IntercompanyBalanceConfirmationDto confirmation,
        IReadOnlyList<IntercompanySettlementInstructionDto> profileInstructions, Guid? except = null)
    {
        ArgumentNullException.ThrowIfNull(confirmation);
        ArgumentNullException.ThrowIfNull(profileInstructions);
        return profileInstructions.Where(item => item.AccountingArrangementId == confirmation.AccountingArrangementId && item.IsActive
            && item.InstructionId != except && !IsReflected(item, confirmation)).ToArray();
    }

    /// <summary>
    /// True when the settlement's journals are already among the journals behind the confirmed balance. A settlement
    /// journal posts under its deterministic draft identity, so this is exact for each side that names an offset account.
    /// A side without one is journalled by hand under an unknown identity; confirmed sides net to zero, so the other
    /// side's journal decides.
    /// </summary>
    public static bool IsReflected(IntercompanySettlementInstructionDto instruction, IntercompanyBalanceConfirmationDto confirmation)
    {
        ArgumentNullException.ThrowIfNull(instruction);
        ArgumentNullException.ThrowIfNull(confirmation);
        var drafted = new[] { (Side: instruction.PartyOne, Party: IntercompanyBalanceConfirmationPartyDto.PartyOne),
                (Side: instruction.PartyTwo, Party: IntercompanyBalanceConfirmationPartyDto.PartyTwo) }
            .Where(item => item.Side.OffsetAccountNodeId is not null).ToArray();
        return drafted.Length > 0 && drafted.All(item => new[] { confirmation.PartyOne, confirmation.PartyTwo }
            .Any(side => side.LedgerBookId == item.Side.LedgerBookId
                && side.JournalEntryIds.Contains(DraftId(instruction.TenantId, instruction.InstructionId, item.Party))));
    }

    /// <summary>One settlement draft, and so one posted journal, identity per instruction and side.</summary>
    public static Guid DraftId(string tenantId, Guid instructionId, IntercompanyBalanceConfirmationPartyDto party)
        => new(Sha256Digest.ComputeBytesUtf8(string.Join(':', "intercompany-settlement-draft-v1", tenantId,
            instructionId.ToString("D"), party.ToString())).AsSpan(0, 16));

    /// <summary>The instruction a proposal request creates, stable across retries and concurrent duplicates of that request.</summary>
    public static Guid ProposedInstructionId(string tenantId, Guid confirmationId, Guid requestId)
        => new(Sha256Digest.ComputeBytesUtf8(string.Join(':', "intercompany-settlement-instruction-v1", tenantId,
            confirmationId.ToString("D"), requestId.ToString("D"))).AsSpan(0, 16));

    /// <summary>Refuses a reused proposal request identity whose terms differ from the retained instruction.</summary>
    public static void RequireSameProposal(IntercompanySettlementInstructionDto retained, ProposeIntercompanySettlementRequest request)
    {
        ArgumentNullException.ThrowIfNull(retained);
        ArgumentNullException.ThrowIfNull(request);
        static string? Account(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        if (retained.ConfirmationId != request.ConfirmationId || retained.ConfirmationVersion != request.ExpectedConfirmationVersion
            || retained.ConfirmationBalanceDigest != request.ExpectedBalanceDigest || retained.Amount != request.Amount
            || !string.Equals(retained.Currency, request.Currency?.Trim(), StringComparison.OrdinalIgnoreCase)
            || retained.SettlementDate != request.SettlementDate
            || retained.PartyOne.OffsetAccountNodeId != Account(request.PartyOneOffsetAccountNodeId)
            || retained.PartyTwo.OffsetAccountNodeId != Account(request.PartyTwoOffsetAccountNodeId))
            throw new InvalidOperationException("This request identity already proposed a settlement with different terms.");
    }

    private static IntercompanySettlementSideDto Side(IntercompanyBalanceConfirmationSideDto side, string? offset)
        => new(side.EntityId, side.LedgerBookId,
            side.TransactionSignedBalance >= 0m ? IntercompanyAccountRoleDto.Receivable : IntercompanyAccountRoleDto.Payable,
            side.TransactionSignedBalance, SideDigest(side), string.IsNullOrWhiteSpace(offset) ? null : offset.Trim());

    /// <summary>
    /// Approves, rejects or cancels the exact retained version. An approved instruction can only be cancelled, and only
    /// when <paramref name="draftsReleased"/> states that no side retains a live or posted settlement journal.
    /// </summary>
    public static IntercompanySettlementInstructionDto Apply(IntercompanySettlementInstructionDto current,
        IntercompanySettlementActionRequest request, string actor, DateTimeOffset at, bool draftsReleased = false)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        if (request.RequestId == Guid.Empty)
            throw new ArgumentException("A settlement action request identity is required.");
        if (request.ExpectedVersion != current.Version)
            throw new InvalidOperationException("The settlement changed since it was shown. Reload it before acting.");
        var reason = Optional(request.Reason, "A reason");
        var status = request.Action switch
        {
            IntercompanySettlementActionDto.Approve => Approve(current, request.Party, actor),
            IntercompanySettlementActionDto.Reject => Close(current, reason, IntercompanySettlementStatusDto.Rejected, "rejected", false),
            IntercompanySettlementActionDto.Cancel => Close(current, reason, IntercompanySettlementStatusDto.Cancelled, "cancelled", draftsReleased),
            _ => throw new InvalidOperationException("A settlement is proposed from a confirmation, not applied to a retained version.")
        };
        var step = new IntercompanySettlementEventDto(Guid.NewGuid(), request.RequestId, request.Action,
            request.Action == IntercompanySettlementActionDto.Approve ? request.Party : null, actor, at, reason);
        return current with { Version = current.Version + 1, Status = status, Events = [.. current.Events, step] };
    }

    private static IntercompanySettlementStatusDto Approve(IntercompanySettlementInstructionDto current,
        IntercompanyBalanceConfirmationPartyDto? party, string actor)
    {
        if (string.Equals(Proposer(current), actor, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("A settlement is approved by someone other than the person who proposed it.");
        var own = party switch
        {
            IntercompanyBalanceConfirmationPartyDto.PartyOne => IntercompanySettlementStatusDto.ApprovedByPartyOne,
            IntercompanyBalanceConfirmationPartyDto.PartyTwo => IntercompanySettlementStatusDto.ApprovedByPartyTwo,
            _ => IntercompanySettlementStatusDto.Approved
        };
        return (current.Status, party) switch
        {
            (IntercompanySettlementStatusDto.Proposed, _) => own,
            (IntercompanySettlementStatusDto.ApprovedByPartyOne, IntercompanyBalanceConfirmationPartyDto.PartyTwo)
                or (IntercompanySettlementStatusDto.ApprovedByPartyTwo, IntercompanyBalanceConfirmationPartyDto.PartyOne)
                => IntercompanySettlementStatusDto.Approved,
            _ when current.Status == own => throw new InvalidOperationException("This side has already approved the settlement."),
            (IntercompanySettlementStatusDto.ApprovedByPartyOne or IntercompanySettlementStatusDto.ApprovedByPartyTwo, null)
                => throw new InvalidOperationException("One side has approved; the other side approves its own side."),
            _ => throw new InvalidOperationException($"A {current.Status} settlement cannot be approved.")
        };
    }

    private static IntercompanySettlementStatusDto Close(IntercompanySettlementInstructionDto current, string? reason,
        IntercompanySettlementStatusDto status, string verb, bool draftsReleased)
    {
        if (reason is null)
            throw new ArgumentException($"A settlement is {verb} with a reason.");
        if (current.Status == IntercompanySettlementStatusDto.Approved)
            return draftsReleased ? status
                : throw new InvalidOperationException("An approved settlement stands while it has a live draft or a journal in effect. Reject its drafts in journal review, or reverse its posted journals and post the reversals, and then cancel it.");
        return current.Status is IntercompanySettlementStatusDto.Proposed or IntercompanySettlementStatusDto.ApprovedByPartyOne
            or IntercompanySettlementStatusDto.ApprovedByPartyTwo
            ? status : throw new InvalidOperationException($"A {current.Status} settlement cannot be {verb}.");
    }

    /// <summary>True when this request already produced a step of the instruction; a reused identity for another step conflicts.</summary>
    public static bool IsReplay(IntercompanySettlementInstructionDto? current, Guid requestId, IntercompanySettlementActionDto action,
        IntercompanyBalanceConfirmationPartyDto? party)
    {
        if (current?.Events.FirstOrDefault(item => item.RequestId == requestId) is not { } step)
            return false;
        var recordedParty = action == IntercompanySettlementActionDto.Approve ? party : null;
        return step.Action == action && step.Party == recordedParty ? true
            : throw new InvalidOperationException("This request identity already recorded a different settlement step.");
    }

    public static string Proposer(IntercompanySettlementInstructionDto current)
        => current.Events.First(item => item.Action == IntercompanySettlementActionDto.Propose).Actor;

    /// <summary>
    /// The advisory finding while settlements approved on or before <paramref name="asOf"/> have not been followed by a
    /// fresh confirmation of today's balances, or null. A settlement clears posted balances, so the balances it settled
    /// are confirmed again before they are relied on.
    /// </summary>
    public static IntercompanyBalanceConfirmationFindingDto? SettledFinding(Guid arrangementId, DateOnly asOf,
        IReadOnlyList<IntercompanySettlementInstructionDto> instructions, IntercompanyBalanceConfirmationDto? current, string? currentDigest)
    {
        var approved = instructions.Where(item => item.AccountingArrangementId == arrangementId
            && item.Status == IntercompanySettlementStatusDto.Approved && item.SettlementDate <= asOf).ToArray();
        if (approved.Length == 0)
            return null;
        var lastApproval = approved.Max(item => item.Events.Last(step => step.Action == IntercompanySettlementActionDto.Approve).RecordedAt);
        var reconfirmed = current is { Status: IntercompanyBalanceConfirmationStatusDto.Confirmed } && currentDigest is not null
            && string.Equals(current.BalanceDigest, currentDigest, StringComparison.Ordinal)
            && current.Events.Where(step => step.Action == IntercompanyBalanceConfirmationActionDto.Confirm)
                .Select(step => step.RecordedAt).DefaultIfEmpty(DateTimeOffset.MinValue).Max() > lastApproval;
        return reconfirmed ? null : new(SettledAwaitingConfirmationCode, FormattableString.Invariant(
            $"{approved.Length} approved settlement(s) dated on or before {asOf:yyyy-MM-dd} have not been confirmed since. Post the settlement drafts, then propose and confirm the settled balances."),
            arrangementId, current?.ConfirmationId);
    }

    public static IntercompanyNettingPermissionDto ProposePermission(string tenantId, string? companyId, string actor,
        ProposeIntercompanyNettingPermissionRequest request, IntercompanyNettingPermissionDto? standing, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        if (request.RequestId == Guid.Empty)
            throw new ArgumentException("A netting permission request identity is required.");
        if (request.AccountingArrangementId == Guid.Empty)
            throw new ArgumentException("An accounting profile is required.");
        if (standing is { Status: IntercompanyNettingPermissionStatusDto.Proposed or IntercompanyNettingPermissionStatusDto.Active })
            throw new InvalidOperationException("A netting permission for this profile is already proposed or active.");
        var reason = Optional(request.Reason, "A reason") ?? throw new ArgumentException("A netting permission is proposed with a reason.");
        return new(Guid.NewGuid(), tenantId, companyId, request.AccountingArrangementId, 1, IntercompanyNettingPermissionStatusDto.Proposed,
            [new(Guid.NewGuid(), request.RequestId, IntercompanyNettingPermissionActionDto.Propose, actor, at, reason)]);
    }

    public static IntercompanyNettingPermissionDto DecidePermission(IntercompanyNettingPermissionDto current, string actor,
        IntercompanyNettingPermissionActionRequest request, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        if (request.RequestId == Guid.Empty)
            throw new ArgumentException("A netting permission action request identity is required.");
        if (request.ExpectedVersion != current.Version)
            throw new InvalidOperationException("The netting permission changed since it was read. Reload it before deciding.");
        var reason = Optional(request.Reason, "A reason");
        var proposer = current.Events.First(item => item.Action == IntercompanyNettingPermissionActionDto.Propose).Actor;
        var status = (request.Action, current.Status) switch
        {
            (IntercompanyNettingPermissionActionDto.Approve, IntercompanyNettingPermissionStatusDto.Proposed)
                => string.Equals(proposer, actor, StringComparison.OrdinalIgnoreCase)
                    ? throw new InvalidOperationException("A netting permission is approved by someone other than the person who proposed it.")
                    : IntercompanyNettingPermissionStatusDto.Active,
            (IntercompanyNettingPermissionActionDto.Reject, IntercompanyNettingPermissionStatusDto.Proposed)
                => reason is null ? throw new ArgumentException("A netting permission is rejected with a reason.") : IntercompanyNettingPermissionStatusDto.Rejected,
            (IntercompanyNettingPermissionActionDto.Disable, IntercompanyNettingPermissionStatusDto.Active)
                => reason is null ? throw new ArgumentException("A netting permission is disabled with a reason.") : IntercompanyNettingPermissionStatusDto.Disabled,
            _ => throw new InvalidOperationException($"A {current.Status} netting permission cannot take the {request.Action} action.")
        };
        return current with
        {
            Version = current.Version + 1,
            Status = status,
            Events = [.. current.Events, new(Guid.NewGuid(), request.RequestId, request.Action, actor, at, reason)]
        };
    }

    /// <summary>
    /// Each entity's net position across the pairs, ordered by entity, and the net transfers from net payers to net
    /// receivers that reproduce them. Largest positions are matched first and ties break on entity identity, so the
    /// same pairs always give the same transfers. Positions sum to zero by construction.
    /// </summary>
    public static (IReadOnlyList<IntercompanyNettingPositionDto> Positions, IReadOnlyList<IntercompanyNettingTransferDto> Transfers)
        Net(IReadOnlyList<IntercompanyNettingPairDto> pairs)
    {
        ArgumentNullException.ThrowIfNull(pairs);
        var net = new SortedDictionary<Guid, decimal>();
        foreach (var pair in pairs)
        {
            if (pair.Amount <= 0m || pair.ReceivableEntityId == pair.PayableEntityId)
                throw new InvalidOperationException("A netted pair needs a positive balance between two different entities.");
            net[pair.ReceivableEntityId] = net.GetValueOrDefault(pair.ReceivableEntityId) + pair.Amount;
            net[pair.PayableEntityId] = net.GetValueOrDefault(pair.PayableEntityId) - pair.Amount;
        }
        var positions = net.Select(item => new IntercompanyNettingPositionDto(item.Key, item.Value)).ToArray();
        var payers = positions.Where(item => item.NetPosition < 0m).OrderBy(item => item.NetPosition).ThenBy(item => item.EntityId)
            .Select(item => (item.EntityId, Remaining: -item.NetPosition)).ToList();
        var receivers = positions.Where(item => item.NetPosition > 0m).OrderByDescending(item => item.NetPosition).ThenBy(item => item.EntityId)
            .Select(item => (item.EntityId, Remaining: item.NetPosition)).ToList();
        var transfers = new List<IntercompanyNettingTransferDto>();
        int p = 0, r = 0;
        while (p < payers.Count && r < receivers.Count)
        {
            var amount = Math.Min(payers[p].Remaining, receivers[r].Remaining);
            transfers.Add(new(payers[p].EntityId, receivers[r].EntityId, amount));
            payers[p] = (payers[p].EntityId, payers[p].Remaining - amount);
            receivers[r] = (receivers[r].EntityId, receivers[r].Remaining - amount);
            if (payers[p].Remaining == 0m)
                p++;
            if (receivers[r].Remaining == 0m)
                r++;
        }
        return (positions, transfers);
    }

    /// <summary>The digest of a run's inputs and results: date, currency, each pinned pair, positions and transfers.</summary>
    public static string RunDigest(DateOnly asOf, DateOnly settlementDate, string currency, IReadOnlyList<IntercompanyNettingPairDto> pairs,
        IReadOnlyList<IntercompanyNettingPositionDto> positions, IReadOnlyList<IntercompanyNettingTransferDto> transfers)
    {
        var text = new StringBuilder("intercompany-netting-run-v1|")
            .Append(asOf.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Append('|')
            .Append(settlementDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Append('|').Append(currency);
        foreach (var pair in pairs.OrderBy(item => item.AccountingArrangementId))
            text.Append("|pair:").Append(pair.AccountingArrangementId.ToString("D")).Append(':').Append(pair.ConfirmationId.ToString("D"))
                .Append(':').Append(pair.ConfirmationVersion.ToString(CultureInfo.InvariantCulture)).Append(':').Append(pair.BalanceDigest)
                .Append(':').Append(pair.ReceivableEntityId.ToString("D")).Append(':').Append(pair.PayableEntityId.ToString("D"))
                .Append(':').Append(pair.Amount.ToString(CultureInfo.InvariantCulture));
        foreach (var position in positions)
            text.Append("|net:").Append(position.EntityId.ToString("D")).Append(':').Append(position.NetPosition.ToString(CultureInfo.InvariantCulture));
        foreach (var transfer in transfers)
            text.Append("|pay:").Append(transfer.PayerEntityId.ToString("D")).Append('>').Append(transfer.ReceiverEntityId.ToString("D"))
                .Append(':').Append(transfer.Amount.ToString(CultureInfo.InvariantCulture));
        return Sha256Digest.ComputeUtf8(text.ToString());
    }

    /// <summary>The instruction a netting run proposes for one profile, stable across retries of the same run request.</summary>
    public static Guid NettingInstructionId(string tenantId, Guid runRequestId, Guid arrangementId)
        => new(Sha256Digest.ComputeBytesUtf8(string.Join(':', "intercompany-netting-instruction-v1", tenantId,
            runRequestId.ToString("D"), arrangementId.ToString("D"))).AsSpan(0, 16));

    /// <summary>The run identity for a run request, stable across retries.</summary>
    public static Guid NettingRunId(string tenantId, Guid runRequestId)
        => new(Sha256Digest.ComputeBytesUtf8(string.Join(':', "intercompany-netting-run-v1", tenantId, runRequestId.ToString("D"))).AsSpan(0, 16));

    private static string? Optional(string? value, string label)
    {
        var text = value?.Trim();
        if (string.IsNullOrEmpty(text))
            return null;
        return text.Length <= MaximumReasonLength ? text : throw new ArgumentException($"{label} of at most {MaximumReasonLength} characters is required.");
    }
}
