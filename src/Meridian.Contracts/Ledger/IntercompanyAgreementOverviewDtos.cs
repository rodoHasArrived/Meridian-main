using System.Text.Json.Serialization;
using Meridian.Contracts.FundStructure;

namespace Meridian.Contracts.Ledger;

/// <summary>
/// How one overview section ended. Empty means the caller may read the source and it has no rows
/// for this agreement; NotPermitted means the source endpoint would refuse this caller.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<IntercompanyOverviewSectionStateDto>))]
public enum IntercompanyOverviewSectionStateDto { Available, Empty, NotPermitted, Unavailable, NotApplicable }

/// <summary>Shared section status. Reason is operator-readable and never names another tenant's records.</summary>
public sealed record IntercompanyOverviewSectionStatusDto(
    IntercompanyOverviewSectionStateDto State, int TotalCount, bool IsTruncated, string? Reason, string SourceRoute);

/// <summary>Agreement-level facts derived only from the caller-visible agreement detail.</summary>
public sealed record IntercompanyAgreementOverviewHeaderDto(
    Guid AgreementId, long AggregateVersion, string Code, string Name,
    Guid PartyOneId, string PartyOneRole, Guid PartyTwoId, string PartyTwoRole,
    IntercompanyAgreementTypeDto AgreementType, string Currency, DateOnly AsOf,
    IntercompanyAgreementStatusDto EffectiveStatus, int? ApplicableVersion, int? LatestApprovedVersion,
    IntercompanyAgreementProposalStateDto? PendingProposalState, IntercompanyAgreementActionDto? PendingProposalAction,
    DateOnly? EffectiveTo, DateOnly? TerminationEffectiveDate, int? DaysToExpiry,
    IReadOnlyList<string> MigrationWarnings);

/// <summary>A dated agreement event inside the overview horizon. Kind: Expiry, Termination or Payment.</summary>
public sealed record IntercompanyOverviewUpcomingDateDto(DateOnly Date, string Kind, string Description);

public sealed record IntercompanyOverviewProfilesSectionDto(
    IntercompanyOverviewSectionStatusDto Status, IReadOnlyList<ResolvedIntercompanyAccountingArrangementDto> Items);

public sealed record IntercompanyOverviewAccrualSchedulesSectionDto(
    IntercompanyOverviewSectionStatusDto Status, IReadOnlyList<IntercompanyAccrualScheduleDto> Items);

public sealed record IntercompanyOverviewProposalsSectionDto(
    IntercompanyOverviewSectionStatusDto Status, IReadOnlyList<IntercompanyProposalDto> Items);

public sealed record IntercompanyOverviewBreaksSectionDto(
    IntercompanyOverviewSectionStatusDto Status, IReadOnlyList<IntercompanyBreakDto> Items);

public sealed record IntercompanyOverviewConfirmationsSectionDto(
    IntercompanyOverviewSectionStatusDto Status, IReadOnlyList<IntercompanyBalanceConfirmationDto> Items,
    IReadOnlyList<IntercompanyBalanceConfirmationFindingDto> Findings);

public sealed record IntercompanyOverviewWorkItemsSectionDto(
    IntercompanyOverviewSectionStatusDto Status, IReadOnlyList<IntercompanyAgreementWorkItemDto> Items);

/// <summary>Count of journal lines that cite this agreement in the book; open the journal-lines route for the lines.</summary>
public sealed record IntercompanyOverviewJournalCoverageSectionDto(
    IntercompanyOverviewSectionStatusDto Status, int CitedLineCount, string? CoverageState);

/// <summary>One ledger book of one legal party. Sections are independent; one failure never hides another.</summary>
public sealed record IntercompanyAgreementOverviewBookDto(
    Guid LedgerBookId, string FundProfileId, Guid EntityId, string PartyRole, string? BookName,
    IntercompanyOverviewProfilesSectionDto Profiles,
    IntercompanyOverviewAccrualSchedulesSectionDto AccrualSchedules,
    IntercompanyOverviewProposalsSectionDto Proposals,
    IntercompanyOverviewBreaksSectionDto Breaks,
    IntercompanyOverviewConfirmationsSectionDto Confirmations,
    IntercompanyOverviewWorkItemsSectionDto WorkItems,
    IntercompanyOverviewJournalCoverageSectionDto JournalCoverage);

/// <summary>Read-only agreement overview. It never approves, posts, settles or changes consolidation.</summary>
public sealed record IntercompanyAgreementOverviewDto(
    IntercompanyAgreementOverviewHeaderDto Header,
    IReadOnlyList<IntercompanyOverviewUpcomingDateDto> UpcomingDates,
    IReadOnlyList<IntercompanyAgreementOverviewBookDto> Books,
    bool BooksTruncated, DateTimeOffset EvaluatedAtUtc, IReadOnlyList<string> Diagnostics);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(IntercompanyAgreementOverviewDto))]
public sealed partial class IntercompanyAgreementOverviewJsonContext : JsonSerializerContext;
