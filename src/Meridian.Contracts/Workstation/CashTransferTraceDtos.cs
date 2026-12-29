using System.Text.Json.Serialization;

namespace Meridian.Contracts.Workstation;

/// <summary>
/// Where one transfer between two of a fund's own external accounts stands at the as-of date.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<CashTransferTraceStatus>))]
public enum CashTransferTraceStatus
{
    /// <summary>Both legs were observed on or before the as-of date.</summary>
    Completed = 0,

    /// <summary>The sending account reported the cash out on or before the as-of date; the receiving account reported it in afterwards.</summary>
    InTransit = 1,

    /// <summary>The receiving account reported the cash in on or before the as-of date; the sending account reported it out afterwards.</summary>
    ReceivedAhead = 2,

    /// <summary>One leg observed, and at least one observed account of the fund has no evidence yet for the days in which the other leg could appear.</summary>
    AwaitingEvidence = 3,

    /// <summary>One leg observed, and no observed account of the fund reported the other leg inside the matching window.</summary>
    NoCounterpartObserved = 4,

    /// <summary>More than one pairing fits and the evidence does not single one out. Nothing was paired.</summary>
    Ambiguous = 5
}

/// <summary>
/// Transfers of cash between a fund's own external accounts (a bank and a broker, two brokers),
/// traced by pairing the outflow one institution reported with the inflow another reported.
/// <para>
/// Every amount is an external observation in the currency it was reported in. Nothing is
/// converted, posted or adjusted, and a pairing is evidence for a reviewer, not a reconciliation
/// decision. Pairs are formed only on equal amount, equal currency, different accounts of the same
/// fund and booking dates within <see cref="WindowDays"/> of each other.
/// </para>
/// </summary>
public sealed record CashTransferTraceDto(
    DateTimeOffset GeneratedAtUtc = default,
    DateOnly AsOfDate = default,
    DateOnly FromDate = default,
    int WindowDays = default,
    IReadOnlyList<CashTransferTraceItemDto> Transfers = default!,
    IReadOnlyList<CashTransferCurrencyPositionDto> Positions = default!,
    IReadOnlyList<CashTransferAccountCoverageDto> Accounts = default!,
    int MovementsWithoutCurrency = default,
    int UnattributedEvidenceEvents = default,
    string AuthorityNote = default!,
    string NextAction = default!)
{
    /// <summary>Each named fund is withheld from transfers, positions and coverage until the competing statements are resolved.</summary>
    public IReadOnlyList<CashTransferBankConflictDto> BankConflicts { get; init; } = [];
}

/// <summary>One blocking statement per affected account. Revision zero includes legacy unnumbered statements.</summary>
public sealed record CashTransferBankConflictDto(
    Guid FundId,
    Guid FundAccountId,
    string AccountName,
    DateOnly StatementDate,
    int Revision,
    IReadOnlyList<Guid> BatchIds);

/// <summary>
/// One traced transfer. <see cref="Amount"/> is positive; the signed amounts each institution
/// reported are on the legs. A leg is <c>null</c> when that side was not observed.
/// </summary>
public sealed record CashTransferTraceItemDto(
    string TransferKey = default!,
    CashTransferTraceStatus Status = default,
    Guid FundId = default,
    string Currency = default!,
    decimal Amount = default,
    CashTransferLegDto? Outflow = null,
    CashTransferLegDto? Inflow = null,
    int? DaysBetweenLegs = null,
    bool? ReferenceAgrees = null,
    int? CandidateCount = null,
    string Note = default!);

/// <summary>
/// One observed cash movement on one account. <see cref="DeclaredTransfer"/> is true when the
/// institution itself typed the movement as a deposit, withdrawal, transfer or journal; a bank
/// statement line carries no such type and is only ever the counterpart of a declared leg.
/// </summary>
public sealed record CashTransferLegDto(
    Guid FundAccountId = default,
    string AccountName = default!,
    string AccountType = default!,
    string? Institution = null,
    DateOnly BookingDate = default,
    DateOnly? ValueDate = null,
    decimal Amount = default,
    string Source = default!,
    bool DeclaredTransfer = default,
    string? TypeLabel = null,
    string? Reference = null,
    string? Description = null,
    string? Evidence = null);

/// <summary>
/// Cash between accounts for one fund in one currency at the as-of date.
/// <para>
/// <see cref="InTransit"/> is cash both institutions have since confirmed: out of one account on
/// or before the as-of date, into the other after it. Summing the accounts' balances at the as-of
/// date leaves it out. <see cref="ReceivedAhead"/> is the reverse and is counted twice by such a
/// sum. The unpaired amounts are one-sided observations and are not part of either figure.
/// An amount is <c>null</c> when there is nothing of that kind, which is not the same as zero.
/// </para>
/// </summary>
public sealed record CashTransferCurrencyPositionDto(
    Guid FundId = default,
    string Currency = default!,
    decimal? InTransit = null,
    int InTransitCount = default,
    decimal? ReceivedAhead = null,
    int ReceivedAheadCount = default,
    decimal? UnpairedOutflows = null,
    int UnpairedOutflowCount = default,
    decimal? UnpairedInflows = null,
    int UnpairedInflowCount = default,
    int AwaitingEvidenceCount = default,
    int AmbiguousCount = default,
    int CompletedCount = default);

/// <summary>
/// What was available to trace from for one account. <see cref="ObservedThrough"/> is the latest
/// date any retained statement, balance or movement speaks for; <c>null</c> means the account has
/// no retained cash evidence, so a transfer to or from it cannot be seen.
/// </summary>
public sealed record CashTransferAccountCoverageDto(
    Guid FundAccountId = default,
    Guid FundId = default,
    string AccountName = default!,
    string AccountType = default!,
    string? Institution = null,
    DateOnly? ObservedThrough = null,
    string? MovementSource = null,
    int MovementCount = default,
    int DeclaredTransferCount = default)
{
    // Bank input counts use the extended booking window, before movement filtering and deduplication.
    public int BankStatementLineCount { get; init; }
    public int BankFeedLineCount { get; init; }
    public int ExcludedBankLineCount { get; init; }
}

/// <summary>
/// An operator's request to raise reconciliation cases for traced transfers they have chosen.
/// The transfers are named by key only; the server traces them again and reads every amount from
/// its own evidence.
/// </summary>
public sealed record CashTransferCaseRequestDto(
    DateOnly AsOfDate = default,
    IReadOnlyList<string> TransferKeys = default!,
    int? WindowDays = null,
    int? LookbackDays = null);

/// <summary>What happened to one requested transfer.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<CashTransferCaseOutcome>))]
public enum CashTransferCaseOutcome
{
    /// <summary>A new case was added to the reconciliation queue.</summary>
    Created = 0,

    /// <summary>A case for this transfer already exists; nothing was added.</summary>
    AlreadyRaised = 1,

    /// <summary>No case was raised; <see cref="CashTransferCaseResultItemDto.Reason"/> says why.</summary>
    NotRaised = 2
}

public sealed record CashTransferCaseResultItemDto(
    string TransferKey = default!,
    CashTransferCaseOutcome Outcome = default,
    string? BreakId = null,
    string? Reason = null);

public sealed record CashTransferCaseResultDto(
    DateOnly AsOfDate = default,
    IReadOnlyList<CashTransferCaseResultItemDto> Cases = default!);
