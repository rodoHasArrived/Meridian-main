using System.Globalization;
using Meridian.Contracts.Workstation;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Meridian.Storage.Ledger;
using Meridian.Strategies.Live;
using Meridian.Strategies.Models;

namespace Meridian.Strategies.Services;

/// <summary>
/// Reads whether the paper and live runs of a strategy version can still trade, and what each run's
/// own fills left it holding. It reads only. Anything it cannot read counts against retiring.
/// </summary>
public sealed class StrategyRetirementChecks(
    IOrderManager? orders,
    Func<IReadOnlyList<RiskEscalationEntry>>? heldOrders,
    StrategyLiveAuthorizationService? authorizations,
    ILedgerJournalLogFactory? journals)
{
    public async Task<(IReadOnlyList<string> Blocking, IReadOnlyList<StrategyRetirementRunDto> Runs)> ReadAsync(
        string strategyId, IReadOnlyList<StrategyRunEntry> runs, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(strategyId);
        ArgumentNullException.ThrowIfNull(runs);
        var blocking = new List<string>();
        var ended = new List<StrategyRetirementRunDto>();
        var ids = runs.Select(static run => run.RunId).ToHashSet(StringComparer.Ordinal);

        // An order that names the strategy but no run could belong to this version.
        bool Belongs(string? runId, string? orderStrategyId) =>
            runId is not null && ids.Contains(runId) ||
            (string.IsNullOrWhiteSpace(runId) || runId == strategyId) && string.Equals(orderStrategyId, strategyId, StringComparison.Ordinal);

        if (Count(orders is null ? null : () => orders.GetOpenOrders().Count(order => Belongs(order.RunId, order.StrategyId))) is not { } working)
            blocking.Add("Open orders could not be read, so it is not known that none is left.");
        else if (working > 0)
            blocking.Add($"{working} order(s) of this version are still open. Cancel them or let them finish.");

        if (Count(heldOrders is null ? null : () => heldOrders().Count(entry =>
                entry.Status is RiskEscalationStatus.PendingApproval or RiskEscalationStatus.Approved &&
                Belongs(entry.RunId, entry.Request.StrategyId))) is not { } held)
            blocking.Add("Orders held for risk approval could not be read, so it is not known that none is left.");
        else if (held > 0)
            blocking.Add($"{held} order(s) of this version are held for risk approval. Resolve them first.");

        foreach (var run in runs)
        {
            if (run.EndedAt is not { } endedAt)
            {
                blocking.Add($"{run.RunType} run {run.RunId} has not ended. Stop it first.");
                continue;
            }

            string? grant = null;
            if (run.RunType == RunType.Live)
            {
                grant = await ReadGrantAsync(run.RunId, ct).ConfigureAwait(false);
                if (grant == "Outstanding")
                    blocking.Add($"Live run {run.RunId} still has a live authorization. Revoke it first.");
                else if (grant is null)
                    blocking.Add($"The live authorization of run {run.RunId} could not be read.");
            }

            var holdings = await ReadHoldingsAsync(run.RunId, ct).ConfigureAwait(false);
            ended.Add(new StrategyRetirementRunDto(
                run.RunId, run.RunType.ToString(), endedAt, holdings is null ? null : holdings.Count == 0,
                holdings switch
                {
                    null => $"Run {run.RunId} has no complete record of its own fills, so its positions are unknown.",
                    { Count: 0 } => $"Run {run.RunId} holds no position by its own fills.",
                    _ => $"Run {run.RunId} still holds {string.Join(", ", holdings.OrderBy(static item => item.Key, StringComparer.OrdinalIgnoreCase)
                        .Select(static item => string.Create(CultureInfo.InvariantCulture, $"{item.Value:G29} {item.Key}")))} by its own fills."
                },
                grant));
        }

        return (blocking, ended);
    }

    private static int? Count(Func<int>? read)
    {
        try
        {
            return read?.Invoke();
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return null;
        }
    }

    private async Task<string?> ReadGrantAsync(string runId, CancellationToken ct)
    {
        try
        {
            return authorizations is null ? null : await authorizations.ReadGrantStateAsync(runId, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return null;
        }
    }

    private async Task<IReadOnlyDictionary<string, decimal>?> ReadHoldingsAsync(string runId, CancellationToken ct)
    {
        try
        {
            return journals is null ? null : await LiveRunJournal.ReadOpenQuantitiesAsync(journals, runId, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return null;
        }
    }
}
