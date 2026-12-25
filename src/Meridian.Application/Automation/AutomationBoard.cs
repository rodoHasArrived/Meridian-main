using System.Globalization;
using Meridian.Contracts.Workstation;
using Microsoft.Extensions.Logging;

namespace Meridian.Application.Automation;

/// <summary>
/// One source of schedules for the board. <paramref name="Read"/> is null when the host has not
/// registered the owning service.
/// </summary>
public sealed record AutomationSource(
    string Id,
    string Name,
    string MissedRule,
    bool Permitted,
    Func<CancellationToken, Task<IReadOnlyList<AutomationScheduleDto>>>? Read);

/// <summary>
/// Collects schedules from the services that own them. It reads only: it starts nothing, stops
/// nothing and keeps no clock of its own.
/// </summary>
public static class AutomationBoard
{
    /// <summary>A source that has not answered by then is reported as unavailable.</summary>
    public static readonly TimeSpan SourceTimeout = TimeSpan.FromSeconds(8);

    private static readonly string[] NotIncluded =
    [
        "Three-way account comparison",
        "Paper-session comparison",
        "Intercompany accruals",
        "Loan interest accruals"
    ];

    public static async Task<AutomationBoardDto> BuildAsync(IReadOnlyList<AutomationSource> sources, DateTimeOffset now,
        ILogger logger, CancellationToken ct, TimeSpan? sourceTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(sources);
        var read = await Task.WhenAll(sources.Select(source => ReadAsync(source, logger, sourceTimeout ?? SourceTimeout, ct))).ConfigureAwait(false);
        return new(now, [.. read.Select(item => item.Source)], [.. read.SelectMany(item => item.Rows)], NotIncluded);
    }

    /// <summary>
    /// The state of an enabled schedule from its due time alone. <paramref name="dueUtc"/> is the earliest due
    /// time with no run recorded since, so passing it by more than <paramref name="grace"/> is a missed run.
    /// </summary>
    public static (AutomationStateDto State, string? Detail) FromDueTime(DateTimeOffset? dueUtc, DateTimeOffset now, TimeSpan grace)
    {
        if (dueUtc is not { } due)
            return (AutomationStateDto.Unknown, "Its next due time is not recorded.");
        if (due > now)
            return (AutomationStateDto.OnSchedule, null);
        return now - due > grace
            ? (AutomationStateDto.Missed, $"Due {Text(due)}. No finished run is recorded since then.")
            : (AutomationStateDto.Due, $"Due {Text(due)}.");
    }

    public static string Text(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);

    /// <summary>The next due time when it is still ahead; a passed one is described by the state instead.</summary>
    public static DateTimeOffset? Upcoming(DateTimeOffset? dueUtc, DateTimeOffset now) => dueUtc > now ? dueUtc : null;

    private static async Task<(AutomationSourceDto Source, IReadOnlyList<AutomationScheduleDto> Rows)> ReadAsync(
        AutomationSource source, ILogger logger, TimeSpan timeout, CancellationToken ct)
    {
        AutomationSourceDto Describe(AutomationSourceStateDto state, int? count, string? detail = null) =>
            new(source.Id, source.Name, state, count, source.MissedRule, detail);

        if (!source.Permitted)
            return (Describe(AutomationSourceStateDto.NotPermitted, null, "You do not have permission to see these schedules."), []);
        if (source.Read is not { } read)
            return (Describe(AutomationSourceStateDto.Unavailable, null, "This host does not run these schedules."), []);

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        try
        {
            // Some owners read files or take a lock before their first await.
            var rows = await Task.Run(() => read(limit.Token), limit.Token).WaitAsync(limit.Token).ConfigureAwait(false);
            return (Describe(AutomationSourceStateDto.Read, rows.Count), rows);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return (Describe(AutomationSourceStateDto.Unavailable, null, "These schedules did not answer in time."), []);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Automation board could not read {SourceId}", source.Id);
            return (Describe(AutomationSourceStateDto.Unavailable, null, "These schedules could not be read. They may not be set up on this host."), []);
        }
    }
}
