using System.Text.Json.Serialization;
using Meridian.Contracts.Ledger;

namespace Meridian.Ledger;

/// <summary>Economic terms a retained unit register is opened with. They do not change afterwards.</summary>
/// <param name="InceptionNavPerUnit">Price used while no units are outstanding.</param>
/// <param name="InceptionDate">First date the class may deal.</param>
public sealed record FundUnitRegisterTerms(string DisplayName, decimal InceptionNavPerUnit, DateOnly InceptionDate);

/// <summary>
/// One order put to a retained dealing. A confirmed subscription names the receipt that confirms
/// its cash, and one receipt can pay for only one order in the register.
/// </summary>
public sealed record FundUnitRegisterOrder(
    string OrderId,
    string InvestorId,
    FundDealingOrderKind Kind,
    decimal? CashAmount,
    decimal? Units,
    FundSubscriptionCashStatus CashStatus = FundSubscriptionCashStatus.NotConfirmed,
    string? CashReceiptReference = null);

/// <summary>
/// The figures a dealing is priced on. Units held and orders already dealt are never supplied by
/// the caller: they come from the retained register.
/// </summary>
/// <param name="CorrectsActivityId">Approved dealing this one replaces, at the same dealing date.</param>
public sealed record FundUnitRegisterDealingInput(
    DateOnly DealingDate,
    DateOnly ValuationDate,
    IReadOnlyList<FundValuationLine> Valuation,
    IReadOnlyList<FundUnitRegisterOrder> Orders,
    string SourceReference,
    Guid? CorrectsActivityId = null,
    IReadOnlyList<string>? EvidenceLinks = null);

/// <summary>A declared distribution to allocate to the register's holders of record.</summary>
/// <param name="CorrectsActivityId">Approved declaration this one replaces, with the same identifier and record date.</param>
public sealed record FundUnitRegisterDistributionInput(
    string DistributionId,
    DateOnly RecordDate,
    DateOnly PaymentDate,
    decimal DeclaredAmount,
    decimal? NetAssetsAtRecordDate,
    string SourceReference,
    Guid? CorrectsActivityId = null,
    IReadOnlyList<string>? EvidenceLinks = null);

/// <summary>
/// Period and prices for a statement built from the register. A price left empty is taken from a
/// dealing or distribution retained on exactly that date; when there is none it stays unavailable.
/// </summary>
public sealed record FundUnitRegisterStatementInput(
    DateOnly PeriodStart,
    DateOnly PeriodEnd,
    decimal? OpeningNavPerUnit = null,
    decimal? ClosingNavPerUnit = null);

public sealed record OpenFundUnitRegisterRequest(Guid CommandId, string ShareClassId, FundUnitRegisterTerms Terms, string Rationale);
public sealed record ProposeFundUnitDealingRequest(Guid CommandId, int ExpectedRevision, FundUnitRegisterDealingInput Dealing, string Rationale);
public sealed record ProposeFundUnitDistributionRequest(Guid CommandId, int ExpectedRevision, FundUnitRegisterDistributionInput Distribution, string Rationale);
public sealed record DecideFundUnitActivityRequest(Guid CommandId, int ExpectedRevision, bool Approve, string Rationale);
/// <summary>Asks to take an approved dealing or distribution out of effect without replacing it.</summary>
public sealed record WithdrawFundUnitActivityRequest(Guid CommandId, int ExpectedRevision, string Rationale);
public sealed record RetainFundUnitStatementRequest(Guid CommandId, int ExpectedRevision, FundUnitRegisterStatementInput Statement, string Rationale);

[JsonConverter(typeof(JsonStringEnumConverter<FundUnitRegisterEventKind>))]
public enum FundUnitRegisterEventKind
{
    Opened = 0,
    DealingProposed = 1,
    DistributionProposed = 2,
    ActivityApproved = 3,
    ActivityRejected = 4,
    StatementRetained = 5,
    WithdrawalProposed = 6,
}

/// <summary>A dealing as proposed: what priced it and the strike that resulted.</summary>
public sealed record FundUnitRegisterDealing(FundUnitRegisterDealingInput Input, FundDealingStrikeResult Strike);

/// <summary>A declaration as proposed and its allocation to holders of record.</summary>
public sealed record FundUnitRegisterDistribution(FundUnitRegisterDistributionInput Input, FundUnitDistributionResult Allocation);

/// <summary>A statement as retained, with where each price came from.</summary>
public sealed record FundUnitRegisterStatement(
    Guid StatementId,
    FundUnitRegisterStatementInput Input,
    FundUnitRegisterNavSource OpeningNavSource,
    FundUnitRegisterNavSource ClosingNavSource,
    FundInvestorUnitStatement Statement);

[JsonConverter(typeof(JsonStringEnumConverter<FundUnitRegisterNavSource>))]
public enum FundUnitRegisterNavSource
{
    Unavailable = 0,
    Supplied = 1,
    RetainedDealing = 2,
    RetainedDistribution = 3,
}

/// <summary>
/// One immutable step in a register's history. Events are only ever appended; a correction is a
/// later event that names what it replaces.
/// </summary>
public sealed record FundUnitRegisterEvent(
    int Revision,
    Guid CommandId,
    string CommandDigest,
    FundUnitRegisterEventKind Kind,
    PrivateCapitalScopeDto Scope,
    string ShareClassId,
    string Actor,
    DateTimeOffset RecordedAt,
    string Rationale)
{
    public FundUnitRegisterTerms? Terms { get; init; }
    public FundUnitRegisterDealing? Dealing { get; init; }
    public FundUnitRegisterDistribution? Distribution { get; init; }

    /// <summary>Activity an approval or rejection decides, or a withdrawal takes out of effect. A proposal's own identity is its command.</summary>
    public Guid? ActivityId { get; init; }
    public FundUnitRegisterStatement? Statement { get; init; }
}

[JsonConverter(typeof(JsonStringEnumConverter<FundUnitActivityStatus>))]
public enum FundUnitActivityStatus
{
    /// <summary>Priced and awaiting an independent decision. It has no effect on units.</summary>
    Proposed = 0,

    /// <summary>In effect.</summary>
    Approved = 1,
    Rejected = 2,

    /// <summary>Was in effect until an approved correction or withdrawal; still readable as it was.</summary>
    Superseded = 3,
}

/// <summary>
/// How an approved activity's retained figures differ from the same inputs run over the register as
/// it stands now. Nothing is repriced: the difference is reported for an operator to correct.
/// </summary>
public sealed record FundUnitActivityReview(decimal? RetainedNavPerUnit, decimal? RecomputedNavPerUnit, string Reason);

/// <summary>
/// A dealing or distribution with its decision and current standing. One with neither is the
/// withdrawal of <paramref name="CorrectsActivityId"/>.
/// </summary>
/// <param name="InvestmentMovementSincePrior">
/// For an approved dealing, net assets before it, less net assets after the previous dealing, plus
/// distributions recorded in between. Subscriptions and redemptions are excluded by construction.
/// A payable left out of the valuation shows up here as an unexplained gain.
/// </param>
public sealed record FundUnitActivity(
    Guid ActivityId,
    FundUnitActivityStatus Status,
    DateOnly EffectiveDate,
    string ProposedBy,
    DateTimeOffset ProposedAt,
    string ProposalRationale,
    string? DecidedBy,
    DateTimeOffset? DecidedAt,
    string? DecisionRationale,
    Guid? CorrectsActivityId,
    Guid? SupersededByActivityId,
    FundUnitRegisterDealing? Dealing,
    FundUnitRegisterDistribution? Distribution,
    decimal? InvestmentMovementSincePrior,
    FundUnitActivityReview? Review)
{
    /// <summary>Whether the reading operator may approve this proposal; set only for a proposal.</summary>
    public bool? CallerMayApprove { get; init; }
}

public sealed record FundUnitRegisterHolding(string InvestorId, decimal Units, decimal Ownership, decimal? ValueAtLastStrike);

/// <summary>A subscription put to an approved dealing before its cash was confirmed. No units exist for it.</summary>
public sealed record FundUnitPendingSubscription(string OrderId, string InvestorId, decimal CashAmount, DateOnly RequestedForDealingDate);

public sealed record FundUnitRegisterStatementSummary(
    Guid StatementId,
    DateOnly PeriodStart,
    DateOnly PeriodEnd,
    string RetainedBy,
    DateTimeOffset RetainedAt,
    int RegisterRevision,
    string InputDigest,
    bool? MatchesCurrentRegister);

/// <summary>A register read at an ownership date and, optionally, as it was known at an earlier time.</summary>
/// <param name="Revision">Number of retained events; the concurrency token for the next command.</param>
/// <param name="AsOf">Holdings are stated at the close of this date.</param>
/// <param name="KnownAt">When set, only events recorded by then were used.</param>
public sealed record FundUnitRegisterView(
    PrivateCapitalScopeDto Scope,
    string ShareClassId,
    int Revision,
    FundUnitRegisterTerms Terms,
    DateOnly AsOf,
    DateTimeOffset? KnownAt,
    decimal UnitsOutstanding,
    DateOnly? LastStrikeDate,
    decimal? LastStrikeNavPerUnit,
    IReadOnlyList<FundUnitRegisterHolding> Holdings,
    IReadOnlyList<FundUnitMovement> Movements,
    IReadOnlyList<FundUnitPendingSubscription> PendingSubscriptions,
    IReadOnlyList<FundUnitActivity> Activities,
    IReadOnlyList<FundUnitRegisterStatementSummary> Statements);

/// <param name="IsReadable">False when this class failed its integrity check; its figures are then unavailable.</param>
public sealed record FundUnitRegisterSummary(
    string ShareClassId,
    string DisplayName,
    bool IsReadable,
    int Revision,
    decimal? UnitsOutstanding,
    DateOnly? LastStrikeDate,
    decimal? LastStrikeNavPerUnit,
    int OpenProposals,
    int ActivitiesNeedingReview);

/// <summary>A statement built from the register, before it is retained.</summary>
public sealed record FundUnitRegisterStatementPreview(
    FundUnitRegisterNavSource OpeningNavSource,
    FundUnitRegisterNavSource ClosingNavSource,
    FundInvestorUnitStatement Statement,
    IReadOnlyList<string> RetentionBlockers);

/// <summary>
/// A retained statement beside what the register would say today for the same period. The retained
/// figures are returned exactly as they were stored.
/// </summary>
/// <param name="Current">Null when the register can no longer state the period; see <paramref name="CurrentUnavailableReason"/>.</param>
public sealed record FundUnitRegisterStatementComparison(
    FundUnitRegisterStatement Retained,
    string RetainedBy,
    DateTimeOffset RetainedAt,
    int RegisterRevision,
    FundInvestorUnitStatement? Current,
    FundInvestorUnitStatementRestatement? Restatement,
    string? CurrentUnavailableReason);

[JsonConverter(typeof(JsonStringEnumConverter<FundUnitLedgerTieStatus>))]
public enum FundUnitLedgerTieStatus
{
    /// <summary>Posted investor equity for this order equals the dealt amount.</summary>
    Matched = 0,

    /// <summary>The order is dealt but no journal carries its identifier.</summary>
    NotPosted = 1,

    /// <summary>A journal exists but its amount, investor or date disagrees.</summary>
    Differs = 2,

    /// <summary>A posted subscription or redemption names no dealt order in this register.</summary>
    NotInRegister = 3,
}

/// <summary>
/// One investor's dealt order or distribution entitlement set against the journals that carry its fund event.
/// </summary>
/// <param name="FundEventId">Order identifier, or for a distribution the class and declaration identifiers joined by a colon.</param>
/// <param name="DealingDate">Dealing date, or the record date of a distribution.</param>
/// <param name="RegisterAmount">Signed capital the register approved: positive for a subscription, negative for a redemption or distribution.</param>
/// <param name="LedgerAmount">Signed net investor equity posted, including any reversal.</param>
public sealed record FundUnitLedgerTieRow(
    string FundEventId,
    string? InvestorId,
    DateOnly? DealingDate,
    decimal? RegisterAmount,
    decimal? LedgerAmount,
    FundUnitLedgerTieStatus Status,
    IReadOnlyList<Guid> JournalEntryIds,
    string? Issue)
{
    /// <summary>Null when the posted capital belongs to no activity in this register.</summary>
    public ManualJournalEntryTypeDto? Kind { get; init; }
    public Guid? ActivityId { get; init; }

    /// <summary>Capital account the posted journals name; null when nothing is posted or they disagree.</summary>
    public string? CapitalAccountId { get; init; }

    /// <summary>Declared payment date of a distribution. A redemption has none: the register holds no payment terms.</summary>
    public DateOnly? PaymentDate { get; init; }

    /// <summary>Cash posted as paid out for this obligation. Null for a subscription, which pays nothing out.</summary>
    public decimal? Paid { get; init; }

    /// <summary>What the approved obligation leaves unpaid, whether or not its payable is posted. Negative when overpaid.</summary>
    public decimal? Outstanding { get; init; }
    public IReadOnlyList<Guid> PaymentJournalEntryIds { get; init; } = [];
}

/// <summary>
/// Approved capital compared with posted accounting. The ledger remains the authority for money and
/// the register for units; neither is adjusted.
/// </summary>
/// <param name="RegisterNetCapital">Subscriptions less redemptions and distributions approved in the register.</param>
/// <param name="IsTied">Every row matches. An unpaid but correctly posted payable is tied.</param>
public sealed record FundUnitLedgerTieOut(
    PrivateCapitalScopeDto Scope,
    string ShareClassId,
    int Revision,
    decimal RegisterNetCapital,
    decimal LedgerNetCapital,
    decimal Difference,
    bool IsTied,
    IReadOnlyList<FundUnitLedgerTieRow> Rows)
{
    /// <summary>Redemptions and distributions approved and not yet paid.</summary>
    public decimal OutstandingPayables => Rows.Sum(static row => Math.Max(0m, row.Outstanding ?? 0m));
}
