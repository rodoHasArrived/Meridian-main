using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Integrations;
using Meridian.Contracts.Plaid;
using Meridian.DataIntegration.FinancialSync;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Storage.FundAccounts;

namespace Meridian.Application.Integrations;

// Keep existing integrations source-compatible as they move to the scoped activity source.
public sealed partial class FinancialSyncOrchestrator
{
    private readonly IPlaidClient? _plaid;

    public FinancialSyncOrchestrator(IFinancialSyncStore store, IFundAccountService accounts, IPlaidClient client)
        : this(store, accounts) => _plaid = client;

    public Task<FinancialSyncRun> ExecuteAsync(FinancialSyncRequest request,
        PlaidClientCredentials credentials, string token, Func<CancellationToken, Task<IDisposable>> reauthorize,
        Func<CancellationToken, Task<IReadOnlyList<AccountBalanceSnapshotDto>>>? readBalances,
        FinancialRecovery? recovery, CancellationToken ct) =>
        ExecuteAsync(request, new PlaidActivitySource(request.Scope, _plaid ?? throw new InvalidOperationException(
            "Use the activity source overload for this orchestrator."), credentials, token),
            reauthorize, readBalances, recovery, ct);
}
