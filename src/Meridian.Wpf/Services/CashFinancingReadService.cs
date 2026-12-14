using Meridian.Contracts.Workstation;
using Meridian.Strategies.Services;
using Meridian.Ui.Shared.Services;

namespace Meridian.Wpf.Services;

/// <summary>Adapts the shared treasury projection to the desktop run browser and cash ladder.</summary>
public sealed class CashFinancingReadService
{
    private const int ProjectionBucketDays = 7;

    private readonly StrategyRunWorkspaceService _runWorkspaceService;
    private readonly FundAccountReadService _fundAccountReadService;
    private readonly BrokeragePortfolioSyncService? _brokerageSync;

    public CashFinancingReadService(
        StrategyRunWorkspaceService runWorkspaceService,
        FundAccountReadService fundAccountReadService,
        BrokeragePortfolioSyncService? brokerageSync = null)
    {
        _runWorkspaceService = runWorkspaceService ?? throw new ArgumentNullException(nameof(runWorkspaceService));
        _fundAccountReadService = fundAccountReadService ?? throw new ArgumentNullException(nameof(fundAccountReadService));
        _brokerageSync = brokerageSync;
    }

    public async Task<CashFinancingSummary> GetAsync(
        string fundProfileId,
        string currency,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var accountsTask = _fundAccountReadService.GetAccountsAsync(fundProfileId, ct);
        var runsTask = _runWorkspaceService.GetRecordedRunsAsync(ct);
        await Task.WhenAll(accountsTask, runsTask).ConfigureAwait(false);

        // Desktop follows its visible run browser for the whole fund. The browser workspace can
        // additionally restrict its run inputs by selected ledger. Keep both scopes at their entry points.
        var runIds = (await runsTask.ConfigureAwait(false))
            .Where(run => string.Equals(run.FundProfileId, fundProfileId, StringComparison.OrdinalIgnoreCase))
            .Select(static run => run.RunId)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var portfoliosTask = Task.WhenAll(runIds.Select(runId => _runWorkspaceService.GetPortfolioAsync(runId, ct)));
        var cashFlowsTask = Task.WhenAll(runIds.Select(runId =>
            _runWorkspaceService.GetCashFlowAsync(runId, currency, ProjectionBucketDays, ct)));
        await Task.WhenAll(portfoliosTask, cashFlowsTask).ConfigureAwait(false);

        var summary = await FundOperationsWorkspaceReadService.BuildTreasurySummaryAsync(
            currency,
            await accountsTask.ConfigureAwait(false),
            await portfoliosTask.ConfigureAwait(false),
            _brokerageSync,
            ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return CashFlowProjectionService.WithFundCashFlows(
            summary, await cashFlowsTask.ConfigureAwait(false), ProjectionBucketDays);
    }
}
