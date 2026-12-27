using System.Text.Json.Serialization;

namespace Meridian.Contracts.Ledger;

/// <summary>
/// Where one intercompany settlement instruction stands (ADR-039). An instruction is approved by each side, or by one
/// caller who holds both books, and never by its proposer. Approval prepares draft journals only; nothing posts here.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<IntercompanySettlementStatusDto>))]
public enum IntercompanySettlementStatusDto
{
    Proposed,
    ApprovedByPartyOne,
    ApprovedByPartyTwo,
    /// <summary>Both sides approved; each side's draft journal may be prepared through its own book.</summary>
    Approved,
    Rejected,
    Cancelled
}

[JsonConverter(typeof(JsonStringEnumConverter<IntercompanySettlementActionDto>))]
public enum IntercompanySettlementActionDto
{
    Propose,
    Approve,
    Reject,
    Cancel
}

/// <summary>
/// One side of a settlement. <see cref="Role"/> is the side's intercompany account that the settlement clears: the
/// receivable for the side whose confirmed balance is positive, the payable for the other. <see cref="OffsetAccountNodeId"/>
/// is the non-intercompany account that takes the other leg (cash, or a netting clearing account); without it no draft
/// is prepared for that side. <see cref="ConfirmedSideDigest"/> pins the side's confirmed posted balance, so a side is
/// drafted only while its own posted balance is unchanged.
/// </summary>
public sealed record IntercompanySettlementSideDto(Guid EntityId, Guid LedgerBookId, IntercompanyAccountRoleDto Role,
    decimal ConfirmedSignedBalance, string ConfirmedSideDigest, string? OffsetAccountNodeId);

/// <summary>One retained step of an instruction; an identical retry of the same request returns the retained step.</summary>
public sealed record IntercompanySettlementEventDto(Guid EventId, Guid RequestId, IntercompanySettlementActionDto Action,
    IntercompanyBalanceConfirmationPartyDto? Party, string Actor, DateTimeOffset RecordedAt, string? Reason);

/// <summary>
/// A settlement of a confirmed reciprocal due-to/due-from balance (W12-ICSETTLE-001). The instruction pins the exact
/// confirmation version and balance digest it settles. <see cref="ConfirmedAmount"/> is the confirmed balance's
/// magnitude; the active instructions pinned to one confirmation never exceed it. Same-currency only: the instruction
/// currency is the agreement's transaction currency and each side's book currency.
/// </summary>
public sealed record IntercompanySettlementInstructionDto(Guid InstructionId, string TenantId, string? CompanyId,
    Guid AccountingArrangementId, Guid IntercompanyAgreementId, Guid ConfirmationId, long ConfirmationVersion,
    string ConfirmationBalanceDigest, DateOnly AsOf, DateOnly SettlementDate, string Currency, decimal Amount,
    decimal ConfirmedAmount, IntercompanySettlementSideDto PartyOne, IntercompanySettlementSideDto PartyTwo, long Version,
    IntercompanySettlementStatusDto Status, IReadOnlyList<IntercompanySettlementEventDto> Events)
{
    public string? PartyOneCompanyId { get; init; }
    public string? PartyTwoCompanyId { get; init; }

    /// <summary>The netting run that proposed this instruction, when it was not proposed on its own.</summary>
    public Guid? NettingRunId { get; init; }

    /// <summary>Counts toward the confirmed amount: not rejected and not cancelled.</summary>
    [JsonIgnore]
    public bool IsActive => Status is not (IntercompanySettlementStatusDto.Rejected or IntercompanySettlementStatusDto.Cancelled);

    [JsonIgnore]
    public bool IsCrossCompany => (PartyOneCompanyId is not null || PartyTwoCompanyId is not null)
        && !string.Equals(PartyOneCompanyId, PartyTwoCompanyId, StringComparison.OrdinalIgnoreCase);

    /// <summary>True when <paramref name="companyId"/> may see the instruction: the proposer's or either side's company.</summary>
    public bool IsVisibleTo(string? companyId)
        => string.Equals(CompanyId, companyId, StringComparison.OrdinalIgnoreCase)
            || (IsCrossCompany && (string.Equals(PartyOneCompanyId, companyId, StringComparison.OrdinalIgnoreCase)
                || string.Equals(PartyTwoCompanyId, companyId, StringComparison.OrdinalIgnoreCase)));
}

/// <summary>
/// Proposes settling part or all of a confirmed balance. <see cref="ExpectedConfirmationVersion"/> and
/// <see cref="ExpectedBalanceDigest"/> are what the operator saw; the proposal is refused if the confirmation or the
/// posted balances moved since. Offset accounts are optional per side.
/// </summary>
public sealed record ProposeIntercompanySettlementRequest(Guid RequestId, Guid ConfirmationId, long ExpectedConfirmationVersion,
    string ExpectedBalanceDigest, decimal Amount, string Currency, DateOnly SettlementDate,
    string? PartyOneOffsetAccountNodeId = null, string? PartyTwoOffsetAccountNodeId = null, string? Reason = null);

/// <summary>Approves, rejects or cancels the exact retained version. A null party approves both sides at once.</summary>
public sealed record IntercompanySettlementActionRequest(Guid RequestId, IntercompanySettlementActionDto Action,
    IntercompanyBalanceConfirmationPartyDto? Party, long ExpectedVersion, string? Reason = null);

/// <summary>Prepares each approved side's draft journal held in the caller's scope; a null party prepares every such side.</summary>
public sealed record CreateIntercompanySettlementDraftsRequest(IntercompanyBalanceConfirmationPartyDto? Party = null);

/// <summary>One side's settlement draft. <see cref="AlreadyRetained"/> marks a draft returned from an earlier request.</summary>
public sealed record IntercompanySettlementDraftReferenceDto(IntercompanyBalanceConfirmationPartyDto Party, Guid LedgerBookId,
    Guid JournalEntryId, bool AlreadyRetained);

/// <summary>The drafts prepared or retained, and each side that was not drafted with the reason.</summary>
public sealed record IntercompanySettlementDraftResultDto(Guid InstructionId, IReadOnlyList<IntercompanySettlementDraftReferenceDto> Drafts,
    IReadOnlyList<string> Skipped);

/// <summary>
/// The instruction after an action. When the action completed approval, <see cref="Drafts"/> reports the drafts prepared
/// for the sides the caller holds; a drafting problem is reported there and never undoes the approval.
/// </summary>
public sealed record IntercompanySettlementActionResultDto(IntercompanySettlementInstructionDto Instruction,
    IntercompanySettlementDraftResultDto? Drafts);

[JsonConverter(typeof(JsonStringEnumConverter<IntercompanyNettingPermissionStatusDto>))]
public enum IntercompanyNettingPermissionStatusDto
{
    Proposed,
    Active,
    Rejected,
    Disabled
}

[JsonConverter(typeof(JsonStringEnumConverter<IntercompanyNettingPermissionActionDto>))]
public enum IntercompanyNettingPermissionActionDto
{
    Propose,
    Approve,
    Reject,
    Disable
}

public sealed record IntercompanyNettingPermissionEventDto(Guid EventId, Guid RequestId, IntercompanyNettingPermissionActionDto Action,
    string Actor, DateTimeOffset RecordedAt, string? Reason);

/// <summary>
/// The reviewed opt-in that lets one approved accounting profile take part in netting runs. One person proposes it with
/// a reason and someone else approves it; it can be rejected or disabled with a reason. Without an active permission a
/// netting run refuses the profile. Tenant-scoped, like the profile itself.
/// </summary>
public sealed record IntercompanyNettingPermissionDto(Guid PermissionId, string TenantId, string? CompanyId,
    Guid AccountingArrangementId, long Version, IntercompanyNettingPermissionStatusDto Status,
    IReadOnlyList<IntercompanyNettingPermissionEventDto> Events);

public sealed record ProposeIntercompanyNettingPermissionRequest(Guid RequestId, Guid AccountingArrangementId, string Reason);

public sealed record IntercompanyNettingPermissionActionRequest(Guid RequestId, IntercompanyNettingPermissionActionDto Action,
    long ExpectedVersion, string? Reason = null);

/// <summary>The non-intercompany account a book uses to clear its netted intercompany balances.</summary>
public sealed record IntercompanyNettingClearingAccountDto(Guid LedgerBookId, string AccountNodeId);

/// <summary>
/// Nets the confirmed balances of the named approved profiles at one date. Every profile must have an active netting
/// permission and a confirmed, unmoved, unsettled balance, and every book must name a clearing account; otherwise the
/// whole run is refused.
/// </summary>
public sealed record RunIntercompanyNettingRequest(Guid RequestId, DateOnly AsOf, DateOnly SettlementDate,
    IReadOnlyList<Guid> AccountingArrangementIds, IReadOnlyList<IntercompanyNettingClearingAccountDto> ClearingAccounts);

/// <summary>One pair's confirmed balance in a netting run; the receivable entity is owed <see cref="Amount"/>.</summary>
public sealed record IntercompanyNettingPairDto(Guid AccountingArrangementId, Guid ConfirmationId, long ConfirmationVersion,
    string BalanceDigest, Guid ReceivableEntityId, Guid PayableEntityId, decimal Amount);

/// <summary>An entity's net position across the run: positive when it is owed on net, negative when it owes.</summary>
public sealed record IntercompanyNettingPositionDto(Guid EntityId, decimal NetPosition);

/// <summary>A suggested net cash movement from a net payer to a net receiver; the transfers reproduce every net position.</summary>
public sealed record IntercompanyNettingTransferDto(Guid PayerEntityId, Guid ReceiverEntityId, decimal Amount);

/// <summary>
/// A retained netting run. Each pair becomes one proposed settlement instruction that clears the pair's balance against
/// each book's clearing account; the instructions are approved and drafted like any other, and nothing posts here. The
/// positions sum to zero across the group.
/// </summary>
public sealed record IntercompanyNettingRunDto(Guid RunId, Guid RequestId, string TenantId, string? CompanyId, DateOnly AsOf,
    DateOnly SettlementDate, string Currency, IReadOnlyList<IntercompanyNettingPairDto> Pairs,
    IReadOnlyList<IntercompanyNettingPositionDto> Positions, IReadOnlyList<IntercompanyNettingTransferDto> NetTransfers,
    IReadOnlyList<Guid> InstructionIds, string Actor, DateTimeOffset RecordedAt, string RunDigest);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(IntercompanySettlementInstructionDto))]
[JsonSerializable(typeof(IReadOnlyList<IntercompanySettlementInstructionDto>))]
[JsonSerializable(typeof(ProposeIntercompanySettlementRequest))]
[JsonSerializable(typeof(IntercompanySettlementActionRequest))]
[JsonSerializable(typeof(CreateIntercompanySettlementDraftsRequest))]
[JsonSerializable(typeof(IntercompanySettlementDraftResultDto))]
[JsonSerializable(typeof(IntercompanySettlementActionResultDto))]
[JsonSerializable(typeof(IntercompanyNettingPermissionDto))]
[JsonSerializable(typeof(IReadOnlyList<IntercompanyNettingPermissionDto>))]
[JsonSerializable(typeof(ProposeIntercompanyNettingPermissionRequest))]
[JsonSerializable(typeof(IntercompanyNettingPermissionActionRequest))]
[JsonSerializable(typeof(RunIntercompanyNettingRequest))]
[JsonSerializable(typeof(IntercompanyNettingRunDto))]
[JsonSerializable(typeof(IReadOnlyList<IntercompanyNettingRunDto>))]
public partial class IntercompanySettlementJsonContext : JsonSerializerContext;

/// <summary>
/// Durable, append-only settlement instructions, netting permissions and netting runs, scoped to the caller's tenant.
/// Instructions are also scoped to the proposing company, or to either side's company across companies. Each append adds
/// the next version; a stale expected version is refused, an exact replay is idempotent, and a new instruction is refused
/// when the active instructions pinned to its confirmation would exceed the confirmed amount.
/// </summary>
public interface IIntercompanySettlementStore
{
    Task<IntercompanySettlementInstructionDto?> GetInstructionAsync(Guid instructionId, string? companyId, CancellationToken ct = default);
    /// <summary>The latest version of every instruction for the profile visible to the company, oldest first.</summary>
    Task<IReadOnlyList<IntercompanySettlementInstructionDto>> ListInstructionsAsync(Guid accountingArrangementId, string? companyId, CancellationToken ct = default);
    /// <summary>The latest version of every instruction a netting run proposed that is visible to the company, oldest first.</summary>
    Task<IReadOnlyList<IntercompanySettlementInstructionDto>> ListNettingRunInstructionsAsync(Guid runId, string? companyId, CancellationToken ct = default);
    /// <summary>
    /// Appends one version. For a new instruction, the profile's active instructions other than
    /// <paramref name="reflectedInstructionIds"/> (those whose journals are already in the pinned confirmation's balance)
    /// must leave room for its amount; the check runs under the profile's write lock.
    /// </summary>
    Task<IntercompanySettlementInstructionDto> AppendInstructionAsync(IntercompanySettlementInstructionDto next, long expectedVersion,
        IReadOnlyCollection<Guid>? reflectedInstructionIds = null, CancellationToken ct = default);

    Task<IntercompanyNettingPermissionDto?> GetNettingPermissionAsync(Guid permissionId, CancellationToken ct = default);
    /// <summary>The latest version of every netting permission for the profile, oldest first.</summary>
    Task<IReadOnlyList<IntercompanyNettingPermissionDto>> ListNettingPermissionsAsync(Guid accountingArrangementId, CancellationToken ct = default);
    Task<IntercompanyNettingPermissionDto> AppendNettingPermissionAsync(IntercompanyNettingPermissionDto next, long expectedVersion, CancellationToken ct = default);

    Task<IntercompanyNettingRunDto?> GetNettingRunAsync(Guid runId, string? companyId, CancellationToken ct = default);
    /// <summary>Retains a run once; an identical replay returns the retained run, a different run with the same identity is refused.</summary>
    Task<IntercompanyNettingRunDto> SaveNettingRunAsync(IntercompanyNettingRunDto run, CancellationToken ct = default);
}

/// <summary>
/// The transaction identity that settlement journals carry on their intercompany lines. Its one exact form is how the
/// ledger, the posting authority and cancellation all recognise a settlement, so nothing else may use the prefix.
/// </summary>
public static class IntercompanySettlementIdentity
{
    public const string TransactionPrefix = "intercompany-settlement:";

    public static string TransactionId(Guid instructionId, IntercompanyBalanceConfirmationPartyDto party)
        => $"{TransactionPrefix}{instructionId:N}:{(party == IntercompanyBalanceConfirmationPartyDto.PartyOne ? "1" : "2")}";

    /// <summary>True when the identity claims to be a settlement's, whether or not it is well formed.</summary>
    public static bool ClaimsSettlement(string? transactionId)
        => transactionId?.Trim().StartsWith(TransactionPrefix, StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>The instruction an exact settlement identity names, or null for any other text.</summary>
    public static Guid? InstructionIdOf(string? transactionId)
        => transactionId?.StartsWith(TransactionPrefix, StringComparison.Ordinal) == true
            && transactionId[TransactionPrefix.Length..].Split(':') is [var id, _] && Guid.TryParseExact(id, "N", out var instruction)
            && (transactionId == TransactionId(instruction, IntercompanyBalanceConfirmationPartyDto.PartyOne)
                || transactionId == TransactionId(instruction, IntercompanyBalanceConfirmationPartyDto.PartyTwo)) ? instruction : null;
}
