namespace Meridian.Contracts.Backtesting;

public sealed record BacktestPreflightRequestDto(
    DateOnly From,
    DateOnly To,
    string DataRoot,
    IReadOnlyList<string>? Symbols = null,
    string? RequiredExecutionModel = null,
    IReadOnlyList<string>? RequiredReplayDataTypes = null)
{
    /// <summary>Fail a known security with nothing recorded in the Security Master by <see cref="To"/>, as the run would.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool RequireTermsRecordedByEnd { get; init; }
}

public sealed record BacktestPreflightReportV2Dto(
    bool IsReadyToRun,
    bool HasWarnings,
    IReadOnlyList<BacktestPreflightCheckResultDto> Checks,
    long TotalDurationMs,
    DateTimeOffset CheckedAt,
    string? SummaryMessage = null);

public sealed record BacktestPreflightCheckResultDto(
    string Name,
    BacktestPreflightCheckStatusDto Status,
    string Message,
    string? Remediation = null,
    IReadOnlyDictionary<string, string>? Details = null);

public enum BacktestPreflightCheckStatusDto : byte
{
    Passed = 0,
    Warning = 1,
    Failed = 2,
}
