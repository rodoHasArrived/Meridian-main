using System.Collections.Concurrent;
using Meridian.Execution.Sdk;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Meridian.Execution.Services;

/// <summary>
/// Result of a single reconciliation pass for one account.
/// </summary>
/// <param name="AccountId">The account that was reconciled.</param>
/// <param name="ProviderName">The brokerage provider used.</param>
/// <param name="MatchedSymbols">Symbols with matching quantities.</param>
/// <param name="DivergentSymbols">Symbols whose quantities diverged beyond tolerance.</param>
/// <param name="MissingInPortfolio">Symbols present in the brokerage but absent locally.</param>
/// <param name="MissingInBrokerage">Symbols held locally but not reported by brokerage.</param>
/// <param name="ReconciledAt">UTC timestamp of the pass.</param>
public sealed record ReconciliationReport(
    string AccountId,
    string ProviderName,
    IReadOnlyList<string> MatchedSymbols,
    IReadOnlyList<string> DivergentSymbols,
    IReadOnlyList<string> MissingInPortfolio,
    IReadOnlyList<string> MissingInBrokerage,
    DateTimeOffset ReconciledAt)
{
    /// <summary>Accounting differences with explicit economic categories.</summary>
    public IReadOnlyList<BrokerAccountingBreak> AccountingBreaks { get; init; } = [];

    /// <summary>Missing evidence prevents this report from proving full accounting coverage.</summary>
    public IReadOnlyList<string> CoverageIssues { get; init; } = [];

    public bool HasCompleteAccountingCoverage => CoverageIssues.Count == 0;

    /// <summary>The registered portfolio the local side came from; two portfolios can hold the same account.</summary>
    public string? PortfolioRunId { get; init; }

    /// <summary>Broker evidence timestamp; absent for position-only providers.</summary>
    public DateTimeOffset? BrokerAsOf { get; init; }

    /// <summary>True when no divergences were found.</summary>
    public bool IsClean => DivergentSymbols.Count == 0
        && MissingInPortfolio.Count == 0
        && MissingInBrokerage.Count == 0
        && AccountingBreaks.Count == 0;
}

/// <summary>
/// Periodically reconciles live paper/brokerage portfolio positions against
/// one coherent <see cref="IBrokeragePortfolioSync"/> snapshot from a connected broker.
/// <para>
/// Which provider is queried first is controlled by <see cref="PositionSyncOptions.ProviderPriority"/>,
/// allowing users to set <c>InteractiveBrokers</c> or <c>Alpaca</c> as the primary source.
/// </para>
/// </summary>
public sealed class PositionReconciliationService
{
    private readonly IReadOnlyList<(string Name, IBrokeragePortfolioSync Sync)> _providers;
    private readonly PortfolioRegistry _registry;
    private readonly IReadOnlyList<IBrokerageActivitySync> _activitySources;
    private readonly PositionSyncOptions _options;
    private readonly ILogger<PositionReconciliationService> _logger;

    private readonly ConcurrentDictionary<string, ReconciliationReport> _lastReports = new(StringComparer.OrdinalIgnoreCase);
    private int _consecutiveFailures;

    /// <summary>The most recent report this process produced for one account.</summary>
    public ReconciliationReport? GetLastReconciliationReport(string accountId) => _lastReports.GetValueOrDefault(accountId);

    public PositionReconciliationService(
        IEnumerable<(string Name, IBrokeragePortfolioSync Sync)> providers,
        PortfolioRegistry registry,
        IOptions<PositionSyncOptions> options,
        ILogger<PositionReconciliationService> logger,
        IEnumerable<IBrokerageActivitySync>? activitySources = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(options);
        _registry = registry;
        _options = options.Value;
        if (_options.DivergenceTolerance < 0m || _options.CashTolerance < 0m || _options.CostBasisTolerance < 0m)
            throw new ArgumentOutOfRangeException(nameof(options), "Reconciliation tolerances must be non-negative.");
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        _activitySources = activitySources?.ToArray() ?? [];

        // Apply user-configured priority order.
        _providers = ApplyPriority(providers?.ToList() ?? [], _options.ProviderPriority);
    }

    /// <summary>
    /// Runs a single reconciliation pass against the highest-priority available provider.
    /// Emits a <see cref="ReconciliationReport"/> per account checked.
    /// </summary>
    public async Task<IReadOnlyList<ReconciliationReport>> ReconcileAsync(CancellationToken ct = default)
    {
        if (_providers.Count == 0)
        {
            _logger.LogDebug("No brokerage portfolio-sync providers registered; skipping reconciliation");
            return [];
        }

        var reports = new List<ReconciliationReport>();

        foreach (var (portfolioRunId, portfolio) in _registry.GetAll())
        {
            foreach (var account in portfolio.Accounts)
            {
                var result = await ReconcileAccountAsync(account.AccountId, portfolio, ct).ConfigureAwait(false);
                if (result is not null)
                {
                    var report = result with { PortfolioRunId = portfolioRunId };
                    reports.Add(report);
                    _lastReports[report.AccountId] = report;

                    if (!report.IsClean)
                    {
                        _logger.LogWarning(
                            "Position reconciliation divergence: account={AccountId} provider={Provider} " +
                            "divergent={Divergent} missingLocal={MissingLocal} missingBrokerage={MissingBrokerage}",
                            report.AccountId,
                            report.ProviderName,
                            string.Join(",", report.DivergentSymbols),
                            string.Join(",", report.MissingInPortfolio),
                            string.Join(",", report.MissingInBrokerage));
                    }
                }
            }
        }

        return reports;
    }

    private async Task<ReconciliationReport?> ReconcileAccountAsync(
        string accountId,
        Meridian.Execution.Models.IMultiAccountPortfolioState portfolio,
        CancellationToken ct)
    {
        foreach (var (providerName, sync) in _providers)
        {
            try
            {
                var snapshot = await sync.GetPortfolioSnapshotAsync(accountId, ct).ConfigureAwait(false);
                if (!string.Equals(snapshot.Account.AccountId, accountId, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Broker reconciliation returned a different account.");
                var brokeragePositions = snapshot.Positions;
                var localAccount = portfolio.GetAccount(accountId)?.TakeSnapshot();

                var localPositions = localAccount?.Positions.ToDictionary(p => p.Symbol, p => (IPosition)p, StringComparer.OrdinalIgnoreCase)
                    ?? new Dictionary<string, IPosition>(StringComparer.OrdinalIgnoreCase);

                var matched = new List<string>();
                var divergent = new List<string>();
                var missingLocal = new List<string>();
                var missingBrokerage = new List<string>();

                var comparison = ReconciliationSetComparer.Compare(
                    localPositions.Values,
                    brokeragePositions,
                    static position => position.Symbol,
                    static position => position.Symbol,
                    StringComparer.OrdinalIgnoreCase);

                foreach (var match in comparison.Matches)
                {
                    var localPos = match.Local;
                    var brokerPos = match.External;
                    var diff = Math.Abs(localPos.ExactQuantity - brokerPos.Quantity);
                    var tolerance = _options.DivergenceTolerance * Math.Abs(localPos.ExactQuantity);

                    if (diff <= tolerance)
                        matched.Add(match.Key);
                    else
                        divergent.Add(match.Key);
                }

                foreach (var brokerPos in comparison.MissingLocal)
                {
                    missingLocal.Add(brokerPos.Symbol);
                }

                foreach (var localPos in comparison.MissingExternal)
                {
                    missingBrokerage.Add(localPos.Symbol);
                }

                var accountingBreaks = new List<BrokerAccountingBreak>();
                var coverageIssues = new List<string>();
                DateTimeOffset? brokerAsOf = null;
                // One coherent snapshot proves account ownership, cash and carrying prices.
                if (localAccount is not null)
                {
                    brokerAsOf = snapshot.RetrievedAt;
                    coverageIssues.Add("Realized P&L was not compared: the broker snapshot does not supply cumulative realized P&L for the local book's inception period. Reconcile retained fill/lot statements for that period.");
                    if (!snapshot.IsComplete)
                        accountingBreaks.Add(new(BrokerAccountingBreakCategory.UnknownActivity,
                            "IncompleteSnapshot", null, null, string.Join("; ", snapshot.CompletenessIssues ?? [])));
                    if (snapshot.Balance.ReportedCash is not { } brokerCash)
                    {
                        coverageIssues.Add("Cash was not compared: the broker did not report a usable cash balance.");
                        if (snapshot.IsComplete)
                            accountingBreaks.Add(new(BrokerAccountingBreakCategory.UnknownActivity,
                                "IncompleteSnapshot", null, null, "Broker cash coverage is missing despite the complete flag."));
                    }
                    else if (Math.Abs(localAccount.Cash - brokerCash) > _options.CashTolerance)
                        accountingBreaks.Add(new(BrokerAccountingBreakCategory.AmountMismatch,
                            "Cash", localAccount.Cash, brokerCash));
                    // The rich account snapshot's loan is the broker's own figure; the balance debit is the
                    // fallback. When neither shows a loan it is unknown, never a reported zero.
                    if ((snapshot.AccountSnapshot?.MarginLoan ?? snapshot.Balance.MarginBalance) is { } brokerMarginLoan)
                    {
                        if (Math.Abs(localAccount.MarginBalance - brokerMarginLoan) > _options.CashTolerance)
                            accountingBreaks.Add(new(BrokerAccountingBreakCategory.AmountMismatch,
                                "MarginLoan", localAccount.MarginBalance, brokerMarginLoan));
                    }
                    else
                    {
                        coverageIssues.Add("Margin loan was not compared: the broker snapshot does not report a margin debit.");
                    }
                    foreach (var match in comparison.Matches)
                    {
                        if (Math.Abs(match.Local.AverageCostBasis - match.External.AverageEntryPrice) > _options.CostBasisTolerance)
                            accountingBreaks.Add(new(BrokerAccountingBreakCategory.AmountMismatch,
                                $"CostBasis:{match.Key}", match.Local.AverageCostBasis, match.External.AverageEntryPrice));
                    }
                    foreach (var symbol in divergent)
                        accountingBreaks.Add(new(BrokerAccountingBreakCategory.AmountMismatch,
                            $"Quantity:{symbol}", localPositions[symbol].ExactQuantity,
                            comparison.Matches.Single(m => string.Equals(m.Key, symbol, StringComparison.OrdinalIgnoreCase)).External.Quantity));
                    foreach (var symbol in missingLocal.Concat(missingBrokerage))
                        accountingBreaks.Add(new(BrokerAccountingBreakCategory.MissingEntry, $"Position:{symbol}", null, null));
                    var activitySync = sync as IBrokerageActivitySync ?? _activitySources.FirstOrDefault(source =>
                        string.Equals(source.ProviderId, sync.ProviderId, StringComparison.OrdinalIgnoreCase));
                    if (activitySync is not null)
                    {
                        var start = new DateTimeOffset(DateTime.UtcNow.Date, TimeSpan.Zero);
                        var activity = await activitySync.GetActivitySnapshotAsync(accountId, start, ct).ConfigureAwait(false);
                        if (!string.Equals(activity.AccountId, accountId, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException("Broker activity returned a different account.");
                        foreach (var entry in activity.Activities ?? [])
                        {
                            if (entry.Category == BrokerageActivityCategory.Other || entry.Subtype == BrokerageActivitySubtype.Other)
                                accountingBreaks.Add(new(BrokerAccountingBreakCategory.UnknownActivity,
                                    entry.EventId, null, entry.NetAmount, entry.ProviderCode));
                        }
                        if (activity.Cursor is { IsComplete: false })
                            accountingBreaks.Add(new(BrokerAccountingBreakCategory.UnknownActivity,
                                "ActivityRetrievalIncomplete", null, null,
                                "The activity cursor has not reached the end of the provider population."));
                    }
                }
                _consecutiveFailures = 0;
                return new ReconciliationReport(
                    AccountId: accountId,
                    ProviderName: providerName,
                    MatchedSymbols: matched,
                    DivergentSymbols: divergent,
                    MissingInPortfolio: missingLocal,
                    MissingInBrokerage: missingBrokerage,
                    ReconciledAt: DateTimeOffset.UtcNow)
                {
                    AccountingBreaks = accountingBreaks,
                    CoverageIssues = coverageIssues,
                    BrokerAsOf = brokerAsOf
                };
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _consecutiveFailures++;
                _logger.LogWarning(ex,
                    "Position sync failed for provider={Provider} (consecutive failures: {Count})",
                    providerName, _consecutiveFailures);
            }
        }

        return null;
    }

    private static IReadOnlyList<(string Name, IBrokeragePortfolioSync Sync)> ApplyPriority(
        List<(string Name, IBrokeragePortfolioSync Sync)> providers,
        IReadOnlyList<string> priority)
    {
        if (priority.Count == 0)
            return providers;

        var ordered = new List<(string Name, IBrokeragePortfolioSync Sync)>();

        // Add prioritised providers first.
        foreach (var name in priority)
        {
            var found = providers.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
            if (found.Sync is not null)
                ordered.Add(found);
        }

        // Append any remaining providers not mentioned in the priority list.
        foreach (var p in providers)
        {
            if (!ordered.Any(o => string.Equals(o.Name, p.Name, StringComparison.OrdinalIgnoreCase)))
                ordered.Add(p);
        }

        return ordered;
    }
}
