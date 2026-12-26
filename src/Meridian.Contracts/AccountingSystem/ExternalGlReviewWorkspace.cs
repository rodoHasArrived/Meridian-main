namespace Meridian.Contracts.AccountingSystem;

public sealed record ExternalGlReviewPeriodDto(Guid PeriodId, string Label, DateOnly StartDate, DateOnly EndDate, string Status);

public sealed record ExternalGlReviewWorkspaceDto(ExternalGlReviewHistoryDto History,
    IReadOnlyList<ExternalGlReviewPeriodDto> Periods, IReadOnlyList<ExternalGlPolicyDto> Policies,
    IReadOnlyList<ExternalGlReviewRunSummaryDto> Runs, IReadOnlyList<ExternalGlReviewExportDto> Transfers,
    bool CanCertify);

public sealed record ExternalGlReviewRunSummaryDto(string RunId, string RequestId, string Status, string RequestedBy,
    DateTimeOffset CreatedAtUtc, int Total, int Completed, int Differences);
