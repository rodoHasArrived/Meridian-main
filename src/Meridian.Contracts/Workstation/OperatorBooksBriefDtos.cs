using System.Text.Json;
using System.Text.Json.Serialization;

namespace Meridian.Contracts.Workstation;

/// <summary>
/// What changed in the company's books after an operator's last visit: reconciliation breaks and
/// corrections posted from the journal workbench. Reading it records no visit and changes nothing.
/// </summary>
public sealed record OperatorBooksBriefDto(
    DateTimeOffset Since,
    DateTimeOffset AsOf,
    BooksBriefBreakSectionDto Breaks,
    BooksBriefCorrectionSectionDto Corrections);

/// <summary>How much of a section was read. Only <see cref="Read"/> supports the statement "nothing changed".</summary>
public enum BooksBriefSectionState : byte
{
    /// <summary>Read completely.</summary>
    Read = 0,

    /// <summary>Some of it is missing or outside the asked scope. Rows are listed; no total is given.</summary>
    Partial = 1,

    /// <summary>The caller may not read it. No rows and no counts.</summary>
    NotPermitted = 2,

    /// <summary>The read failed. No rows and no counts.</summary>
    Unavailable = 3
}

/// <summary>What happened to a break. Only <see cref="Resolved"/> says the difference was explained or fixed.</summary>
public enum BooksBriefBreakChange : byte
{
    Opened = 0,
    Reopened = 1,
    Resolved = 2,

    /// <summary>Accepted without being fixed. The difference may remain.</summary>
    Waived = 3,

    /// <summary>Another case replaced it. The difference may remain there.</summary>
    Superseded = 4,

    /// <summary>Closed as not a real break.</summary>
    Dismissed = 5
}

/// <summary>Each break is counted once, by what it is now.</summary>
/// <param name="FoundAgain">Differences that began before the visit and got a new case from a later run. Not listed and not in <paramref name="Opened"/>.</param>
public sealed record BooksBriefBreakCountsDto(int Opened, int Reopened, int Resolved, int Waived, int Superseded, int Dismissed, int FoundAgain);

/// <summary>Breaks that opened, reopened or closed. <see cref="Counts"/> is null unless the section was read completely.</summary>
public sealed record BooksBriefBreakSectionDto(
    BooksBriefSectionState State,
    string? Reason,
    BooksBriefBreakCountsDto? Counts,
    IReadOnlyList<BooksBriefBreakDto> Rows,
    bool HasMore);

/// <param name="AlsoOpened">The break also opened after the visit, so it opened and closed in between.</param>
/// <param name="Difference">The difference the source reported, or null when it is not known.</param>
public sealed record BooksBriefBreakDto(
    string BreakId,
    string RunId,
    string? FundAccountId,
    Guid? LedgerBookId,
    string? AccountingPeriodId,
    string Title,
    BooksBriefBreakChange Change,
    bool AlsoOpened,
    DateTimeOffset At,
    OperatorWorkItemAmountDto? Difference);

public enum BooksBriefCorrectionKind : byte
{
    PriorPeriodAdjustment = 0,
    Reversal = 1,
    Rebook = 2
}

/// <summary>
/// Corrections posted from the journal workbench. Lending and automatic adjustments are not in it.
/// <see cref="Count"/> is null unless the section was read completely.
/// </summary>
public sealed record BooksBriefCorrectionSectionDto(
    BooksBriefSectionState State,
    string? Reason,
    int? Count,
    IReadOnlyList<BooksBriefCorrectionDto> Rows,
    bool HasMore);

/// <param name="Amount">Total debits, or null when the lines are not all in one currency.</param>
public sealed record BooksBriefCorrectionDto(
    Guid JournalEntryId,
    string FundProfileId,
    Guid? LedgerBookId,
    BooksBriefCorrectionKind Kind,
    DateTimeOffset PostedAt,
    OperatorWorkItemAmountDto? Amount);

/// <summary>Wire format of the books brief.</summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, UseStringEnumConverter = true)]
[JsonSerializable(typeof(OperatorBooksBriefDto))]
public sealed partial class OperatorBooksBriefJsonContext : JsonSerializerContext;
