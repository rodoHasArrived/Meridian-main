namespace Meridian.Backtesting.Sdk;

/// <summary>
/// Shape rules for selecting a broker fee schedule, shared by <see cref="BacktestRequest"/> and
/// <see cref="CostAndFillSettings"/>. Whether the id names a schedule the host ships, and whether the
/// pinned version is the one it carries, is checked by the backtesting engine against its catalog.
/// </summary>
public static class CommissionScheduleSelection
{
    /// <summary>Longest accepted schedule id or version.</summary>
    public const int MaxLength = 128;

    public static IReadOnlyList<string> Validate(BacktestCommissionKind kind, string? scheduleId, string? scheduleVersion)
    {
        var problems = new List<string>();
        if (kind == BacktestCommissionKind.BrokerSchedule)
        {
            if (string.IsNullOrWhiteSpace(scheduleId))
                problems.Add("Choose a broker fee schedule.");
            if (string.IsNullOrWhiteSpace(scheduleVersion))
                problems.Add("Pin the broker fee schedule version.");
            if (scheduleId is { Length: > MaxLength } || scheduleVersion is { Length: > MaxLength })
                problems.Add($"Broker fee schedule ids and versions are at most {MaxLength} characters.");
            if (scheduleId is not null && scheduleId != scheduleId.Trim()
                || scheduleVersion is not null && scheduleVersion != scheduleVersion.Trim())
                problems.Add("Broker fee schedule ids and versions cannot have surrounding spaces.");
        }
        else if (scheduleId is not null || scheduleVersion is not null)
        {
            problems.Add($"A broker fee schedule applies only to the {nameof(BacktestCommissionKind.BrokerSchedule)} commission kind, not {kind}.");
        }

        return problems;
    }
}
