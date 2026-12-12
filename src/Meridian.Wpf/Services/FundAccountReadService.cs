using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Ui.Shared.Services;
using Meridian.Contracts.Workstation;

namespace Meridian.Wpf.Services;

/// <summary>
/// Operator-facing fund account projections built above <see cref="IFundAccountService"/>.
/// </summary>
public sealed class FundAccountReadService
{
    private readonly IFundAccountService _fundAccountService;

    public FundAccountReadService(IFundAccountService fundAccountService)
    {
        _fundAccountService = fundAccountService ?? throw new ArgumentNullException(nameof(fundAccountService));
    }

    public Task<IReadOnlyList<FundAccountSummary>> GetAccountsAsync(
        string fundProfileId,
        CancellationToken ct = default)
        => FundOperationsWorkspaceReadService.ReadFundAccountSummariesAsync(
            _fundAccountService, FundProfileKeyTranslator.ToFundId(fundProfileId), ct);

    public Task<IReadOnlyList<BankAccountSnapshot>> GetBankSnapshotsAsync(
        string fundProfileId,
        CancellationToken ct = default)
        => FundOperationsWorkspaceReadService.ReadFundBankSnapshotsAsync(
            _fundAccountService, FundProfileKeyTranslator.ToFundId(fundProfileId), ct);
}
